using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using Etch.ProviderData;
using DXP;
using EDP;

namespace Etch.Plugin;

internal static partial class RenderActions
{
    private const int MaxCaptures = 512;
    private const string RenderCacheVersion = "native-render-v19-one-frame-fit-underfill"; // bump whenever the renderer output can change
    private const int RenderToDcMaxAttempts = 8;
    private const int ColdVerificationInterval = 32;
    private static readonly Lazy<string> WorkerSha256 = new(() => HashFile(typeof(RenderActions).Assembly.Location));
    private static readonly Lazy<string> NativeBuildIdentity = new(() =>
    {
        var executable = Environment.ProcessPath ?? throw new ApiException(503, "ALTIUM_EXECUTABLE_UNAVAILABLE", "Cannot bind renderer identity without the native executable.");
        // Altium's own build only: an Altium upgrade may change rendering, an etch rebuild does not.
        return string.Join("|", FileVersionInfo.GetVersionInfo(executable).FileVersion ?? "unknown", "sha256:" + HashFile(executable));
    });
    private static readonly ConcurrentDictionary<string, string> ColdExpectedHashes = new(StringComparer.OrdinalIgnoreCase);
    internal sealed record SchDocCapture(string name, string path, string source_sha256, string capture_hash, string capture_path, string format, string backend, string cache, bool stable, string cache_version, string worker_sha256, string generator_identity, string binding_hash, int width, int height, string? vector_path = null, string? vector_sha256 = null);
    private sealed record CaptureResult(string name, int part, string view, string? layer, string path, string sha256, string cache, bool stable, int? stable_frames = null, int? sampled_frames = null, int? width = null, int? height = null, object? editor_bounds = null, object? camera_state = null, string? render_backend = null, object? cold_visual_comparison = null, object? pixel_mapping = null);
    private sealed record ResourceBinding(string Type, string Id, string Sha256, string[] SelectedUniqueIds);
    private sealed record LayerVisibility(PCB.IPCB_LayerObject_V7 Layer, bool Displayed, PCB.TV6_Layer V6);
    private sealed record CameraPose(float LookX, float LookY, float LookZ, float QuatX, float QuatY, float QuatZ, float QuatW, double Zoom, float UpX, float UpY, float UpZ, bool HasUp);
    private sealed record CameraOrientation(float QuatX, float QuatY, float QuatZ, float QuatW, float UpX, float UpY, float UpZ);
    private sealed record ComponentBounds3D(double MinX, double MinY, double MinZ, double MaxX, double MaxY, double MaxZ);
    [ThreadStatic] private static FullPcbDisplayScope? activePcbDisplayScope;
    // FullPcbDisplayScope.Dispose never throws (a throw there would replace the action's own exception). A restore
    // failure is parked here and ManagedActions.Execute raises it once the action has otherwise succeeded.
    [ThreadStatic] private static ApiException? pendingDisplayRestoreFailure;
    internal static void ResetDisplayRestoreFailure() => pendingDisplayRestoreFailure = null;
    internal static void ThrowIfDisplayRestoreFailed()
    {
        var failure = pendingDisplayRestoreFailure;
        pendingDisplayRestoreFailure = null;
        if (failure is not null)
            throw failure;
    }

    private sealed class ViewConfigurationSnapshot(GraphicalViewConfigurationInterface.IPCBGraphicalViewConfiguration1 value)
    {
        private readonly GraphicalViewConfigurationInterface.IPCBGraphicalViewConfiguration1 configuration = value;
        private readonly RT_PCB.TFromToDisplayMode padTypes = value.GetState_PadTypesDisplayMode(), fromTos = value.GetState_FromTosDisplayMode();
        private readonly bool specialStrings = value.GetState_DisplaySpecialStrings(), origin = value.GetState_ShowOriginMarker(), padNets = value.GetState_ShowPadNets(), padNumbers = value.GetState_ShowPadNumbers(), viaNets = value.GetState_ShowViaNets(), viaSpan = value.GetState_ShowViaSpan(), multiConnections = value.GetState_MultiColoredConnections(), rooms3d = value.GetState_ShowRooms3d(), system3d = value.GetState_UseSysColorsFor3D(), perspective = value.GetState_IsPerspective();
        private readonly uint workspace3d = value.GetState_3DWorkspaceColor(), workspaceBegin = value.GetState_WorkspaceBeginColor(), workspaceEnd = value.GetState_WorkspaceEndColor();
        private readonly float workspace3dOpacity = value.GetState_3DWorkspaceColorOpacity();
        public GraphicalViewConfigurationInterface.IPCBGraphicalViewConfiguration1 Restore()
        {
            configuration.SetState_PadTypesDisplayMode(padTypes);
            configuration.SetState_FromTosDisplayMode(fromTos);
            configuration.SetState_DisplaySpecialStrings(specialStrings);
            configuration.SetState_ShowOriginMarker(origin);
            configuration.SetState_ShowPadNets(padNets);
            configuration.SetState_ShowPadNumbers(padNumbers);
            configuration.SetState_ShowViaNets(viaNets);
            configuration.SetState_ShowViaSpan(viaSpan);
            configuration.SetState_MultiColoredConnections(multiConnections);
            configuration.SetState_ShowRooms3d(rooms3d);
            configuration.SetState_UseSysColorsFor3D(system3d);
            configuration.SetState_3DWorkspaceColor(workspace3d);
            configuration.SetState_WorkspaceBeginColor(workspaceBegin);
            configuration.SetState_WorkspaceEndColor(workspaceEnd);
            configuration.SetState_3DWorkspaceColorOpacity(workspace3dOpacity);
            configuration.SetState_IsPerspective(perspective);
            return configuration;
        }
    }

    internal static object RenderLibrary(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("render.library");
        if (parameters.ValueKind != JsonValueKind.Object)
            throw new ApiException(400, "INVALID_PARAMS", "render.library requires an object.");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        var output = config.RequireAllowedPath(RequiredString(parameters, "output_directory"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        if (path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase))
            JsonFields.Only(parameters, "render.library PcbLib params", "path", "output_directory", "width", "height", "force", "components", "views", "layers", "formats", "projection", "camera_fov_deg", "camera_distance");
        else if (path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase))
            JsonFields.Only(parameters, "render.library SchLib params", "path", "output_directory", "width", "height", "force", "symbols", "formats");
        else
            throw new ApiException(409, "UNSUPPORTED_LIBRARY_KIND", "render.library supports PcbLib and SchLib.");
        Directory.CreateDirectory(output);
        var width = IntValue(parameters, "width", 1600, 640, 4096);
        var height = IntValue(parameters, "height", 1000, 480, 4096);
        var force = BoolValue(parameters, "force", false);
        var perspective = path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) && ReadPerspective(parameters);
        var (cameraFov, cameraDistance) = ReadCameraOptions(parameters, perspective);
        using var style = new RenderStyleScope(new RenderStyle(perspective, false, cameraFov, cameraDistance));
        try
        {
            return path.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase)
                ? RenderPcbLib(client, path, output, parameters, width, height, force)
                : path.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase)
                    ? RenderSchLib(client, path, output, parameters, width, height, force)
                    : throw new ApiException(409, "UNSUPPORTED_LIBRARY_KIND", "render.library supports PcbLib and SchLib.");
        }
        finally
        {
            _componentHashes = null;
        }
    }

    // Fields are checked by RenderDocument (RenderStyle.cs), the only caller.
    private static object RenderDocumentCore(IClient client, JsonElement parameters)
    {
        using var profSpan = Prof.Span("render.document");
        var config = ServerConfig.Load();
        var path = config.RequireAllowedPath(RequiredString(parameters, "path"));
        var output = config.RequireAllowedPath(RequiredString(parameters, "output_directory"));
        if (!File.Exists(path))
            throw new ApiException(404, "FILE_NOT_FOUND", path);
        Directory.CreateDirectory(output);
        var width = IntValue(parameters, "width", 1600, 640, 4096);
        var height = IntValue(parameters, "height", 1000, 480, 4096);
        var force = BoolValue(parameters, "force", false);
        var pcb = path.EndsWith(".PcbDoc", StringComparison.OrdinalIgnoreCase);
        // Harness Design wiring diagrams and layout drawings are schematic-server sheets: same 2D sheet path.
        var harnessSheet = path.EndsWith(".WirDoc", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".LdrDoc", StringComparison.OrdinalIgnoreCase);
        var sch = path.EndsWith(".SchDoc", StringComparison.OrdinalIgnoreCase) || harnessSheet;
        if (harnessSheet)
            AutomationModule.LeaseDocumentPaths([path]);   // not a render-budget document kind: declare it so lifecycle closes it
        var draftsman = path.EndsWith(".PCBDwf", StringComparison.OrdinalIgnoreCase);
        if (!pcb && !sch && !draftsman)
            throw new ApiException(409, "UNSUPPORTED_DOCUMENT_KIND", "render.document supports PcbDoc, SchDoc, WirDoc, LdrDoc and PCBDwf.");
        var sourceHash = HashFile(path);
        var views = Strings(parameters, "views");
        var layers = Strings(parameters, "layers");
        if (views.Length == 0 && layers.Length == 0)
            views = ["2d"];
        views = views.Select(CanonicalView).ToArray();
        // Fixed display names canonicalise here; any other name is a board-stack layer (inner
        // signal/plane, "L<n>") resolved once against the opened board (ResolveRequestedLayers).
        layers = layers.Select(value => FixedLayerName(value) ?? (string.IsNullOrWhiteSpace(value) ? throw new ApiException(400, "UNKNOWN_LAYER", "Empty layer name.") : value.Trim())).ToArray();
        RequireUnique(views, "views");
        RequireUnique(layers, "layers");
        if (sch && views.Any(value => value != "2d"))
            throw new ApiException(400, "SCHEMATIC_3D_UNSUPPORTED", "SchDoc supports only 2d rendering.");
        if (sch && layers.Length > 0)
            throw new ApiException(400, "SCHEMATIC_LAYERS_UNSUPPORTED", "SchDoc does not have PCB display layers.");
        if (draftsman && views.Any(value => value != "2d"))
            throw new ApiException(400, "DRAFTSMAN_VIEW_UNSUPPORTED", "PCBDwf supports only 2d rendering.");
        if (draftsman && layers.Length > 0)
            throw new ApiException(400, "DRAFTSMAN_LAYERS_UNSUPPORTED", "PCBDwf does not have PCB display layers.");
        if (views.Length + layers.Length > MaxCaptures)
            throw new ApiException(400, "TOO_MANY_CAPTURES", $"Maximum is {MaxCaptures}.");
        var selected = Strings(parameters, "selected_unique_ids");
        RequireUnique(selected, "selected_unique_ids");
        // highlight / pcb_region_nm / camera (RenderHighlight.cs): validated before any native work.
        // sch_region_mils (RenderSchRegion.cs): a SchDoc crop, validated before ReadFraming so conflicts name it.
        var schRegion = ReadSchRegion(parameters, sch, views, layers);
        var framing = ReadFraming(parameters, pcb, sch, draftsman, views, layers, selected, width, height);
        var restored = new List<(PCB.IPCB_Primitive value, bool selected)>();
        if (draftsman && selected.Length > 0)
            throw new ApiException(400, "DRAFTSMAN_SELECTION_UNSUPPORTED", "PCBDwf item-focused rendering is not yet exposed; render the native fitted sheet.");
        var resource = ReadResourceBinding(parameters, selected);
        if (resource is not null && !force && TryCachedResourceCaptures(path, output, resource, views, layers, width, height, out var cachedCaptures))
            return ResourceRenderResult(pcb, sch, path, sourceHash, resource, cachedCaptures, null, true);
        var editor = pcb ? "pcbdoc" : sch ? "schdoc" : "draftsman";
        // Read-only guard (ReadOnlyDocumentGuard) for every SchDoc render and the framed paths: changed bytes or an edit fail
        // RENDER_MUTATED_FILE; a flag-only mark (disk bytes and in-memory fingerprint unchanged) is restored by the guard.
        // SCH-RENDER-DIRTY: the plain sheet render (focus=document) ran unguarded and left Top/MCU modified in memory
        // (BENCH1-SHOTS2), so a later close_project refused. A document that is already loaded is guarded from before the
        // show, so a mark set while showing it is covered too.
        var guarded = sch || framing is not null || schRegion is not null;
        var loadedBefore = guarded ? IClientHelper.GetDocumentByPath(client, path) : null;
        var modifiedBefore = guarded && (loadedBefore?.GetModified() ?? false);
        ReadOnlyDocumentGuard BeginGuard(IServerDocument target) => ReadOnlyDocumentGuard.Begin(target, path, "render.document",
            static (message, details) => new ApiException(500, "RENDER_MUTATED_FILE", message, details)).ReportingModifiedAfter();
        var earlyGuard = loadedBefore is not null ? BeginGuard(loadedBefore) : null;
        var document = WorkspaceActions.OpenShownDocument(client, pcb ? "PCB" : sch ? "SCH" : "PCBDRAWING", path);
        var guard = guarded ? earlyGuard ?? BeginGuard(document) : null;
        if (guard is not null && (framing is not null || schRegion is not null) && !modifiedBefore && guard.InitiallyModified)
            throw new ApiException(500, "RENDER_MUTATED_FILE", "Showing the document for render.document set the document modified flag.", new { path, modified_before = false, modified_after = true });
        // PCB capture below is rendered directly from IPCB_GraphicalView into
        // an exact-size DC.  It neither reads nor requires an editor HWND, so
        // demanding a visible TPCBView_GraphicalForm here made the native
        // path fail in background/fresh sessions despite a healthy board and
        // graphical view.  SchDoc and Draftsman still use their native editor
        // canvases and therefore retain the bounded visibility preflight.
        if (!pcb)
        {
            EnsureMainWindow();
            WaitForEditor(client, editor, 60000);
        }
        RequireFocusedDocument(client, path);
        var restoredSch = new List<(SCH.ISch_GraphicalObject value, bool selected)>();
        SCH.ISch_Document? schDocument = null;
        using var panels = pcb ? new PanelScope(null) : HideCapturePanels(client);
        if (framing is not null && guard is not null)
            return guard.Seal(RenderFramed(client, path, output, sourceHash, pcb, width, height, framing, panels));
        Func<object> render = () =>
        {
            if (pcb && selected.Length > 0)
            {
                var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
                var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
                var found = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    iterator.SetState_FilterAll();
                    for (var value = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); value is not null; value = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    {
                        var old = value.GetState_Selected();
                        restored.Add((value, old));
                        var id = value.GetState_UniqueId();
                        var choose = selected.Contains(id, StringComparer.Ordinal);
                        value.SetState_Selected(choose);
                        if (choose)
                            found.Add(id);
                    }
                }
                finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
                var missing = selected.Where(value => !found.Contains(value)).ToArray();
                if (missing.Length > 0)
                    throw new ApiException(404, "PCB_PRIMITIVE_NOT_FOUND", "Selected native UniqueIDs were not found.", new
                    {
                        missing
                    });
            }
            if (sch && selected.Length > 0)
            {
                var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
                var nativeDocument = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                schDocument = nativeDocument;
                var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(nativeDocument) ?? throw new ApiException(422, "SCHDOC_ITERATOR_UNAVAILABLE", path);
                var found = new HashSet<string>(StringComparer.Ordinal);
                try
                {
                    for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                    {
                        try
                        {
                            var graphical = value as SCH.ISch_GraphicalObject;
                            if (graphical is null)
                                continue;
                            var old = graphical.GetState_Selection();
                            var id = value.GetState_UniqueId();
                            var choose = selected.Contains(id, StringComparer.Ordinal);
                            graphical.SetState_Selection(choose);
                            restoredSch.Add((graphical, old));
                            if (choose)
                                found.Add(id);
                        }
                        catch (Exception error) { AutomationModule.WriteDiagnostic("sch-render-selection-skip", $"Skipping non-selectable {value.GetState_IdentifierString()}: {error.Message}"); }
                    }
                }
                finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(nativeDocument, ref owned); }
                var missing = selected.Where(value => !found.Contains(value)).ToArray();
                if (missing.Length > 0)
                    throw new ApiException(404, "SCHEMATIC_PRIMITIVE_NOT_FOUND", "Selected native UniqueIDs were not found.", new
                    {
                        missing
                    });
                schDocument.GraphicallyInvalidate();
                panels.HideVisible();
                Pump(120);
            }
            var pcbBoard = pcb ? PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(PCB.GlobalVars.PCBServer!, path) : null;
            var pcbGraphical = pcb ? PCB.IPCB_BoardHelper.GetState_MainGraphicalView(pcbBoard ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path)) : null;
            // Layers resolve once, before any view capture, so UNKNOWN/AMBIGUOUS/DUPLICATE_LAYER fail fast.
            var resolvedLayers = pcbBoard is not null && layers.Length > 0 ? ResolveRequestedLayers(pcbBoard, layers) : null;
            using var pcbDisplay = pcbBoard is null ? null : new FullPcbDisplayScope(pcbBoard);
            using var pcbViewport = pcbGraphical is null ? null : new TemporaryPcbViewport(pcbGraphical, width, height);
            DXP.IRect? pcbSourceRect = pcbGraphical is null ? null : new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
            DXP.IRect? pcbDestinationRect = pcbGraphical is null ? null : new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
            CameraPose? selectedTwoDFrame = null;
            ComponentBounds3D? selectedBounds = null;
            if (pcb && selected.Length > 0)
            {
                selectedBounds = ReadSelectedBounds3D(pcbBoard!, selected);
                // Rebuild Altium's native display list before selected-object
                // evidence. Transient DRC objects can be removed from the board
                // model while their cached overlay remains paintable until a
                // native view-state transition occurs.
                GraphicalInterface.IPCBGraphicalViewInterface nativeGraphical;
                try
                {
                    nativeGraphical = (GraphicalInterface.IPCBGraphicalViewInterface)(object)pcbGraphical!;
                }
                catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", pcbGraphical!.GetType().FullName ?? pcbGraphical.GetType().Name, new { error = error.Message }); }
                EnsurePcb3D(pcbGraphical!, nativeGraphical);
                EnsurePcb2D(client, pcbBoard!);
                ApplyBoundsFit2D(pcbBoard!, (int)selectedBounds.MinX, (int)selectedBounds.MinY, (int)selectedBounds.MaxX, (int)selectedBounds.MaxY, width, height);
                selectedTwoDFrame = ReadCameraPose(pcbGraphical!, "2d");
            }
            var captures = new List<object>();
            SchRegionCalibration? schCalibration = null;
            CaptureResult? schVector = null;
            string? schVectorFailure = null;
            CaptureResult? schSheetVector = null;
            string? schSheetFailure = null;
            object? schRegionMapping = null;
            foreach (var view in views)
            {
                object? camera = null;
                if (pcb)
                {
                    if (selected.Length == 0)
                        camera = SetPcbView(client, pcbBoard!, view, width, height);
                    else if (view == "2d")
                    {
                        EnsurePcb2D(client, pcbBoard!);
                        ApplyBoundsFit2D(pcbBoard!, (int)selectedBounds!.MinX, (int)selectedBounds.MinY, (int)selectedBounds.MaxX, (int)selectedBounds.MaxY, width, height);
                    }
                    else
                    {
                        ApplyDirectCamera(pcbBoard!, CanonicalOrientation(view), view, selectedTwoDFrame!, selectedBounds!, width / (double)height, pcbDestinationRect!, pcbSourceRect!, width, height, false, 0.85);
                        camera = CameraState(pcbGraphical!, view, false, view == "top" ? 0 : 0.10, view == "top" ? "selected-exact-native-2d-frame" : "selected-native-bounds-verified-3d-fit");
                    }
                }
                else if (sch)
                {
                    var nativeSch = schDocument ?? SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                    if (schRegion is not null)
                        schVector = SchRegionMath.FallbackOnException((out string? why) => TrySchRegionVector(nativeSch, output, Path.GetFileNameWithoutExtension(path), schRegion, out why),
                            error => error is ApiException, out schVectorFailure);   // review U6c F5: unexpected errors -> canvas fallback
                    if (schRegion is not null && schVector is null)
                    {
                        panels.HideVisible();
                        schCalibration = CalibrateSchRegion(client, nativeSch, document);
                    }
                    if (schRegion is null && selected.Length == 0)
                        schSheetVector = TrySchSheetVector(nativeSch, output, Path.GetFileNameWithoutExtension(path), out schSheetFailure);
                    ZoomSchematic(nativeSch, selected.Length > 0);
                    // Selection is a framing mechanism, not design content.  Preserve
                    // the fitted viewport but clear its handles before capture; the
                    // caller's prior selection is restored by the outer finally.
                    if (selected.Length > 0)
                    {
                        foreach (var state in restoredSch)
                            state.value.SetState_Selection(false);
                        nativeSch.GraphicallyInvalidate();
                        Pump(120);
                    }
                }
                else
                    ReOverlay.Require(o => o.Draftsman, "draftsman.fit_sheet").FitSheet(client);
                if (pcb)
                    captures.Add(CaptureStablePcb(pcbGraphical!, pcbDestinationRect!, pcbSourceRect!, path, sourceHash, output, Path.GetFileNameWithoutExtension(path), view, null, width, height, camera));
                else
                {
                    panels.HideVisible();
                    if (schVector is not null)
                    {
                        schRegionMapping = schVector.pixel_mapping;
                        captures.Add(schVector);
                    }
                    else if (schRegion is not null)
                    {
                        var regionSch = schDocument ?? SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", path);
                        var region = CaptureSchRegion(client, schCalibration!, regionSch, path, sourceHash, output, Path.GetFileNameWithoutExtension(path), schRegion, selected.Length > 0 ? "Zoom_Selected" : "Zoom_All");
                        region = region with { render_backend = "native editor canvas (vector region crop unavailable: " + schVectorFailure + ")" };
                        schRegionMapping = region.pixel_mapping;
                        captures.Add(region);
                    }
                    else if (schSheetVector is not null)
                    {
                        schRegionMapping = schSheetVector.pixel_mapping;
                        captures.Add(schSheetVector);
                    }
                    else if (sch && selected.Length == 0)
                        captures.Add(CaptureStable(client, path, sourceHash, output, Path.GetFileNameWithoutExtension(path), 0, view, null, width, height, force, editor,
                                camera ?? new { canvas_settle = SettleSchCanvas(client, schDocument ?? SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(SCH.GlobalVars.SchServer!, path)!, panels) })
                            with { render_backend = "native editor canvas, unobscured (vector sheet export unavailable: " + schSheetFailure + ")" });
                    else
                        captures.Add(CaptureStable(client, path, sourceHash, output, Path.GetFileNameWithoutExtension(path), 0, view, null, width, height, force, editor, camera));
                }
            }
            if (resolvedLayers is not null)
                foreach (var layer in resolvedLayers)
                    captures.Add(CapturePcbLayer(client, path, sourceHash, output, Path.GetFileNameWithoutExtension(path), pcbBoard!, layer, width, height, force, "pcbdoc", mapPixels: true));
            object? pixelMapping = pcb && selected.Length > 0 && views.Length == 1 && views[0] == "2d" && layers.Length == 0
                ? BuildPcbPixelMapping(path, selected, width, height) : schRegionMapping;
            if (resource is not null)
                captures = StoreResourceCaptures(path, output, resource, captures, views, layers, resolvedLayers, width, height).Cast<object>().ToList();
            if (resource is not null)
                return ResourceRenderResult(pcb, sch, path, sourceHash, resource, captures.Cast<CaptureResult>().ToArray(), pixelMapping, false);
            return new
            {
                status = "succeeded",
                kind = pcb ? "PcbDoc" : harnessSheet ? Path.GetExtension(path).TrimStart('.') : sch ? "SchDoc" : "PCBDwf",
                path,
                source_sha256 = sourceHash,
                focus = schRegion is not null ? (selected.Length == 0 ? "sch-region" : "sch-region-selected") : selected.Length == 0 ? "document" : "native-unique-ids",
                selected_unique_ids = selected,
                capture_count = captures.Count,
                captures,
                pixel_mapping = pixelMapping,
                layers_resolved = LayerReport(resolvedLayers),
                panel_suppression = new
                {
                    sdk_panels = panels.HiddenSdkPanels,
                    floating_window_count = panels.HiddenFloatingWindowCount,
                    restored_on_scope_exit = true
                },
                layer_render_mode = layers.Length > 0 ? "Altium configured native Single-Layer Mode with typed current-layer/visibility gates" : null,
                capture_backend = pcb ? "IPCB_GraphicalView.RenderToDC" : schSheetVector is not null || schVector is not null ? "native vector export" : "native editor canvas",
                authority = pcb ? "Altium exact-resolution temporary viewport and typed native selection" : "Altium native editor canvas with typed native selection"
            };
        };
        object result;
        try { result = render(); }
        finally { foreach (var state in restored) try { state.value.SetState_Selected(state.selected); } catch { } foreach (var state in restoredSch) try { state.value.SetState_Selection(state.selected); } catch { } if (schDocument is not null) try { schDocument.GraphicallyInvalidate(); } catch { } }
        // Verified after the selection restore above; an exception leaves the flag as found (never reset).
        return guard is null ? result : guard.Seal(result);
    }

    internal static IReadOnlyList<SchDocCapture> CaptureSchDocSheets(IClient client, IReadOnlyList<(string Path, string Name, string SourceSha256)> sheets, string outputDirectory, int width = 1600, int height = 1000, bool force = false)
    {
        if (sheets.Count == 0)
            return [];
        if (sheets.Count > MaxCaptures)
            throw new ApiException(400, "TOO_MANY_CAPTURES", $"Maximum is {MaxCaptures}.");
        var output = ServerConfig.Load().RequireAllowedPath(outputDirectory);
        Directory.CreateDirectory(output);
        var results = new SchDocCapture[sheets.Count];
        var pending = new List<int>();
        for (var index = 0; index < sheets.Count; index++)
        {
            var sheet = sheets[index];
            if (!force && TryCachedSchDocCapture(output, sheet.Name, sheet.Path, sheet.SourceSha256, width, height, out var cached))
                results[index] = cached;
            else
                pending.Add(index);
        }
        if (pending.Count == 0)
            return results;
        AutomationModule.ReportActivity("render.batch", "Starting native SchDoc capture batch", 0, pending.Count, new
        {
            sheet_count = pending.Count,
            cache_hits = sheets.Count - pending.Count,
            restart_safe = false
        });
        var completed = 0;
        foreach (var index in pending)
        {
            var sheet = sheets[index];
            if (!File.Exists(sheet.Path))
                throw new ApiException(404, "SCHDOC_NOT_FOUND", sheet.Path);
            var document = OpenedModifiedDocuments.Open(client, "SCH", sheet.Path) ?? throw new ApiException(422, "SCHDOC_OPEN_FAILED", sheet.Path);
            ForegroundLease.ShowDocument(client, document);
            document.Focus();
            var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable.");
            var schematic = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, sheet.Path) ?? throw new ApiException(422, "SCHDOC_NATIVE_UNAVAILABLE", sheet.Path);
            SchDocCapture result;
            var svgPath = Path.Combine(output, sheet.SourceSha256 + ".svg");
            if (TrySchDocNativeSvg(schematic, svgPath))
            {
                var hash = HashFile(svgPath);
                result = BoundSchDocCapture(sheet.Name, sheet.Path, sheet.SourceSha256, hash, svgPath, "svg", SchSvgBackend, "miss", width, height, svgPath, hash);
            }
            else
            {
                EnsureMainWindow();
                WaitForEditor(client, "schdoc", 60000);
                RequireFocusedDocument(client, sheet.Path);
                ZoomSchematic(schematic, false);
                Pump(180);
                using var panels = HideCapturePanels(client);
                panels.HideVisible();
                Pump(120);
                var emfPath = Path.Combine(output, sheet.SourceSha256 + ".emf");
                string? vectorPath = null;
                string? vectorSha = null;
                var format = "png";
                var backend = "native editor canvas";
                if (TrySchDocMetafile(server, schematic, sheet.Path, emfPath))
                {
                    vectorPath = emfPath;
                    vectorSha = HashFile(emfPath);
                    format = "emf";
                    backend = "ISch_ServerInterface.CreateDocumentPainter + DrawToMetafile";
                }
                var capture = CaptureStable(client, sheet.Path, sheet.SourceSha256, output, sheet.SourceSha256, 0, "2d", null, width, height, true, "schdoc", requireUnobscured: vectorPath is null);
                var pngPath = Path.Combine(output, sheet.SourceSha256 + ".png");
                if (!string.Equals(Path.GetFullPath(capture.path), Path.GetFullPath(pngPath), StringComparison.OrdinalIgnoreCase))
                    File.Copy(capture.path, pngPath, true);
                var shippedPath = vectorPath ?? pngPath;
                var shippedHash = vectorSha ?? HashFile(pngPath);
                result = BoundSchDocCapture(sheet.Name, sheet.Path, sheet.SourceSha256, shippedHash, shippedPath, format, backend, "miss", width, height, vectorPath, vectorSha);
            }
            File.WriteAllText(Path.Combine(output, sheet.SourceSha256 + ".capture.json"), JsonSerializer.Serialize(result, JsonOptions.Indented));
            results[index] = result;
            completed++;
            AutomationModule.ReportActivity("render.capture", $"Captured {sheet.Name} ({completed}/{pending.Count})", completed, pending.Count, new
            {
                sheet = sheet.Name,
                format = result.format,
                cache = "miss",
                restart_safe = false
            });
        }
        AutomationModule.ReportActivity("render.complete", "Native SchDoc capture batch complete", pending.Count, pending.Count, new
        {
            sheet_count = pending.Count,
            restart_safe = true
        });
        return results;
    }

    private static SchDocCapture BoundSchDocCapture(string name, string path, string sourceSha256, string captureHash, string capturePath, string format, string backend, string cache, int width, int height, string? vectorPath, string? vectorSha256)
    {
        var worker = WorkerSha256.Value;
        var generator = RendererFingerprint("2d", null, width, height) + "|" + backend;
        var binding = HashText(string.Join("|", sourceSha256, worker, generator, captureHash, format, width, height));
        return new SchDocCapture(name, path, sourceSha256, captureHash, capturePath, format, backend, cache, true, RenderCacheVersion, worker, generator, binding, width, height, vectorPath, vectorSha256);
    }

    private static bool TryCachedSchDocCapture(string output, string name, string path, string sourceSha256, int width, int height, out SchDocCapture capture)
    {
        capture = null!;
        var sidecar = Path.Combine(output, sourceSha256 + ".capture.json");
        if (!File.Exists(sidecar))
            return false;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(sidecar));
            var root = document.RootElement;
            var format = root.GetProperty("format").GetString() ?? "";
            var capturePath = root.GetProperty("capture_path").GetString() ?? "";
            var captureHash = root.GetProperty("capture_hash").GetString() ?? "";
            var cacheVersion = root.GetProperty("cache_version").GetString() ?? "";
            var worker = root.GetProperty("worker_sha256").GetString() ?? "";
            var generator = root.GetProperty("generator_identity").GetString() ?? "";
            var binding = root.GetProperty("binding_hash").GetString() ?? "";
            var storedWidth = root.GetProperty("width").GetInt32();
            var storedHeight = root.GetProperty("height").GetInt32();
            if (format is not ("svg" or "emf"))
                return false;
            if (cacheVersion != RenderCacheVersion || worker != WorkerSha256.Value || storedWidth != width || storedHeight != height)
                return false;
            var fullCapture = Path.GetFullPath(capturePath);
            var fullOutput = Path.GetFullPath(output).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullCapture.StartsWith(fullOutput, StringComparison.OrdinalIgnoreCase) || !File.Exists(fullCapture) || !string.Equals(HashFile(fullCapture), captureHash, StringComparison.OrdinalIgnoreCase))
                return false;
            if (format == "svg" && !HasPhysicalSvgPageSize(capturePath))
                return false;
            if (!string.Equals(root.GetProperty("source_sha256").GetString(), sourceSha256, StringComparison.OrdinalIgnoreCase))
                return false;
            var backend = root.TryGetProperty("backend", out var backendValue) ? backendValue.GetString() ?? "" : "";
            if (generator != RendererFingerprint("2d", null, width, height) + "|" + backend || binding != HashText(string.Join("|", sourceSha256, worker, generator, captureHash, format, width, height)))
                return false;
            capture = new SchDocCapture(name, path, sourceSha256, captureHash, capturePath, format, backend,
                "hit", true, cacheVersion, worker, generator, binding, width, height,
                root.TryGetProperty("vector_path", out var vector) && vector.ValueKind == JsonValueKind.String ? vector.GetString() : null,
                root.TryGetProperty("vector_sha256", out var vectorHash) && vectorHash.ValueKind == JsonValueKind.String ? vectorHash.GetString() : null);
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static bool TryExportSheetSvg(SCH.ISch_Document schematic, string svgPath) => TrySchDocNativeSvg(schematic, svgPath);

    internal const string SchSvgTypedBackend = "PainterFactory.Instance.GetMetafilePainter + ISCHPainter.Export_ToSvg (typed)";

    /// <summary>The overlay's name-lookup export when ETCH_RE_ROUTES selects sch-svg and the overlay is present;
    /// otherwise (the default, and every build without the overlay) the typed export.</summary>
    private static ISchPainterRe? SchSvgOverlayRoute => PublicRoutes.Use(PublicRoutes.SchSvg) ? null : ReOverlay.Current?.SchPainter;

    internal static string SchSvgBackend => SchSvgOverlayRoute?.Backend ?? SchSvgTypedBackend;

    /// <summary>Vector sheet export (typed public route by default, see <see cref="SchSvgOverlayRoute"/>).
    /// Half-turn text is rewritten upright as Altium shows it (SchSvgText) for every caller, sheet and region alike.</summary>
    private static bool TrySchDocNativeSvg(SCH.ISch_Document schematic, string svgPath, bool stamp = true)
    {
        var exported = SchSvgOverlayRoute is { } overlay ? overlay.TryExportSvg(schematic, svgPath, stamp) : TypedTrySchDocNativeSvg(schematic, svgPath, stamp);
        if (!exported)
            return false;
        var text = File.ReadAllText(svgPath);
        var upright = SchSvgText.UprightHalfTurnText(text, out var rewritten);
        if (rewritten > 0)
            File.WriteAllText(svgPath, upright);
        return true;
    }

    /// <summary>Native schematic vector export through typed calls only: PainterFactory is a public class of
    /// Altium.Sch.DataModel and every member used is metadata-public. Display flags off (selections, errors, watermark,
    /// comments), full detail on; the SVG must exist and carry an svg root; stamped exports get the physical page size
    /// and viewBox from the native sheet (container only, paths and text untouched).</summary>
    internal static bool TypedTrySchDocNativeSvg(SCH.ISch_Document schematic, string svgPath, bool stamp = true)
    {
        try
        {
            var painter = Altium.Sch.DataModel.Utils.PainterFactory.Instance.GetMetafilePainter();
            if (painter is null)
                return false;
            painter.SetState_DisplaySelections(false);
            painter.SetState_DisplayErrors(false);
            painter.SetState_PaintWaterMark(false);
            painter.SetState_DrawComments(false);
            painter.SetState_DrawFullDetail(true);
            painter.Export_ToSvg((SCHInterfaces.IGraphicalObject)schematic, svgPath);
            if (!File.Exists(svgPath) || new FileInfo(svgPath).Length < 32)
                return false;
            if (!File.ReadAllText(svgPath).Contains("<svg", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!stamp)
                return true;
            if (!StampSchDocSvgPageSize(schematic, svgPath))
                throw new ApiException(422, "SCHDOC_SVG_PAGE_SIZE_UNAVAILABLE", "Native sheet extents could not be converted into an SVG page size.", DescribeSchDocSheet(schematic));
            return HasPhysicalSvgPageSize(svgPath);
        }
        catch (Exception)
        {
            try
            {
                if (File.Exists(svgPath))
                    File.Delete(svgPath);
            }
            catch { }
            return false;
        }
    }

    private static bool TrySchDocMetafile(SCH.ISch_ServerInterface server, SCH.ISch_Document schematic, string sourcePath, string emfPath) =>
        ReOverlay.Current?.SchPainter?.TryExportMetafile(server, schematic, sourcePath, emfPath) ?? false;

    private static void TrySetPainterBool(object painter, string methodName, bool value)
    {
        try
        {
            painter.GetType().GetMethod(methodName, BindingFlags.Instance | BindingFlags.Public)?.Invoke(painter, [value]);
        }
        catch { }
    }

    private static readonly Regex SvgRootTag = new(@"<svg\b[^>]*>", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SvgSheetRect = new(@"<rect\s+x\s*=\s*""(?<x>[^""]+)""\s+y\s*=\s*""(?<y>[^""]+)""\s+width\s*=\s*""(?<w>[^""]+)""\s+height\s*=\s*""(?<h>[^""]+)""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SvgPhysicalWidth = new(@"\bwidth\s*=\s*""[0-9]+(?:\.[0-9]+)?mm""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SvgPhysicalHeight = new(@"\bheight\s*=\s*""[0-9]+(?:\.[0-9]+)?mm""", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    internal static object DescribeSchDocSheet(SCH.ISch_Document schematic)
    {
        var style = SCH.ISch_DocumentHelper.GetState_SheetStyle(schematic);
        var orientation = SCH.ISch_DocumentHelper.GetState_WorkspaceOrientation(schematic);
        var unit = SCH.ISch_DocumentHelper.GetState_Unit(schematic);
        var unitSystem = SCH.ISch_DocumentHelper.GetState_UnitSystem(schematic);
        object? virt = null;
        try
        {
            virt = RectSnapshot(SCH.ISch_DocumentHelper.Graphical_VirtualRectangle(schematic));
        }
        catch (Exception error) { virt = error.GetType().Name; }
        return new
        {
            sheet_style = style.ToString(),
            orientation = orientation.ToString(),
            unit = unit.ToString(),
            unit_system = unitSystem.ToString(),
            use_custom = schematic.GetState_UseCustomSheet(),
            custom_style = schematic.GetState_CustomSheetStyle(),
            sheet_size_x = schematic.GetState_SheetSizeX(),
            sheet_size_y = schematic.GetState_SheetSizeY(),
            custom_x = schematic.GetState_CustomX(),
            custom_y = schematic.GetState_CustomY(),
            virtual_rectangle = virt,
            resolved_mm = TryReadSchDocSheetSizeMm(schematic, null, out var widthMm, out var heightMm, out var resolvedStyle)
                ? new
                {
                    width_mm = widthMm,
                    height_mm = heightMm,
                    style = resolvedStyle
                } : null
        };
    }

    private static bool StampSchDocSvgPageSize(SCH.ISch_Document schematic, string svgPath)
    {
        var text = File.ReadAllText(svgPath);
        if (!TryExtractSheetRect(text, out var sheetX, out var sheetY, out var sheetW, out var sheetH, out var landscape))
            return false;
        if (!TryReadSchDocSheetSizeMm(schematic, landscape, out var widthMm, out var heightMm, out var style))
            return false;
        // Review U6c F1: StampSvgRoot scales x and y independently; a size whose aspect differs from the drawn sheet would
        // distort the page silently, so it is refused (SCHDOC_SVG_PAGE_SIZE_UNAVAILABLE) instead.
        if (SchRegionMath.SheetAspectProblem(sheetW, sheetH, widthMm, heightMm) is not null)
            return false;
        var stamped = StampSvgRoot(text, widthMm, heightMm, sheetX, sheetY, sheetW, sheetH, style);
        File.WriteAllText(svgPath, stamped);
        return HasPhysicalSvgPageSize(svgPath);
    }

    internal static string StampSvgRoot(string text, double widthMm, double heightMm, double sheetX, double sheetY, double sheetW, double sheetH, string style)
    {
        // Illustrator uses width/height as an artboard origin at (0,0) and
        // ignores viewBox. Altium's scene is Y-up (sheet y is negative), so a
        // bare viewBox leaves the page blank. Wrap the authored scene in a
        // translate+scale; do not rewrite paths, text, or placement.
        var pxW = widthMm / 25.4 * 72.0;
        var pxH = heightMm / 25.4 * 72.0;
        var scaleX = pxW / sheetW;
        var scaleY = pxH / sheetH;
        var viewBox = "0 0 " + FormatSvgNumber(pxW) + " " + FormatSvgNumber(pxH);
        var transform = "scale(" + FormatSvgNumber(scaleX) + "," + FormatSvgNumber(scaleY) + ") translate(" + FormatSvgNumber(-sheetX) + "," + FormatSvgNumber(-sheetY) + ")";
        var width = FormatSvgMillimetres(widthMm);
        var height = FormatSvgMillimetres(heightMm);
        var stamped = SvgRootTag.Replace(text, match =>
        {
            var tag = match.Value;
            tag = Regex.Replace(tag, @"\s+width\s*=\s*""[^""]*""", " width=\"" + width + "\"", RegexOptions.IgnoreCase);
            tag = Regex.Replace(tag, @"\s+height\s*=\s*""[^""]*""", " height=\"" + height + "\"", RegexOptions.IgnoreCase);
            if (Regex.IsMatch(tag, @"\s+viewBox\s*=", RegexOptions.IgnoreCase))
                tag = Regex.Replace(tag, @"\s+viewBox\s*=\s*""[^""]*""", " viewBox=\"" + viewBox + "\"", RegexOptions.IgnoreCase);
            else
                tag = tag.Insert(4, " viewBox=\"" + viewBox + "\"");
            if (!tag.Contains("data-sheet-style=", StringComparison.OrdinalIgnoreCase))
                tag = tag.Insert(4, " data-sheet-style=\"" + style + "\"");
            return tag;
        }, 1);
        var open = SvgRootTag.Match(stamped);
        var close = stamped.LastIndexOf("</svg>", StringComparison.OrdinalIgnoreCase);
        if (!open.Success || close < 0 || close <= open.Index + open.Length)
            return stamped;
        var inner = stamped.Substring(open.Index + open.Length, close - (open.Index + open.Length));
        if (inner.Contains("id=\"etch-sheet-page\"", StringComparison.Ordinal))
            return stamped;
        return stamped.Substring(0, open.Index + open.Length) + "<g id=\"etch-sheet-page\" transform=\"" + transform + "\">" + inner + "</g>" + stamped.Substring(close);
    }

    private static string FormatSvgMillimetres(double value) => value.ToString("0.###", CultureInfo.InvariantCulture) + "mm";
    private static string FormatSvgNumber(double value) => value.ToString("0.##############", CultureInfo.InvariantCulture);

    private static bool HasPhysicalSvgPageSize(string svgPath)
    {
        var text = File.ReadAllText(svgPath);
        return SvgPhysicalWidth.IsMatch(text) && SvgPhysicalHeight.IsMatch(text) && text.Contains("id=\"etch-sheet-page\"", StringComparison.Ordinal) && text.Contains("viewBox=\"0 0 ", StringComparison.Ordinal) && !text.Contains("width=\"0\"", StringComparison.Ordinal);
    }

    private static string ReadSvgHeader(string svgPath)
    {
        using var stream = File.OpenRead(svgPath);
        var buffer = new char[Math.Min(4096, Math.Max(32, (int)stream.Length))];
        using var reader = new StreamReader(stream);
        var read = reader.Read(buffer, 0, buffer.Length);
        return new string(buffer, 0, read);
    }

    private static bool TryExtractSheetRect(string text, out double x, out double y, out double width, out double height, out bool landscape)
    {
        x = 0;
        y = 0;
        width = 0;
        height = 0;
        landscape = true;
        var match = SvgSheetRect.Match(text);
        if (!match.Success)
            return false;
        if (!double.TryParse(match.Groups["x"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out x))
            return false;
        if (!double.TryParse(match.Groups["y"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out y))
            return false;
        if (!double.TryParse(match.Groups["w"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out width))
            return false;
        if (!double.TryParse(match.Groups["h"].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out height))
            return false;
        if (width <= 0 || height <= 0)
            return false;
        landscape = width >= height;
        return true;
    }

    private static bool TryReadSchDocSheetSizeMm(SCH.ISch_Document schematic, bool? drawnLandscape, out double widthMm, out double heightMm, out string styleName)
        => TryReadSchDocSheetSizeMm(schematic, drawnLandscape, out widthMm, out heightMm, out styleName, out _);

    /// <summary>The drawn sheet size: native GetState_SheetSizeX/Y (GetState_CustomX/Y for a custom sheet) first; the ISO/ANSI
    /// style table only when the native extent is unreadable. Altium's own sheet styles are not ISO sizes (host 2026-12-03
    /// test-board ADC sheet: style "A3" = 15500 x 11100 mil = 393.7 x 281.94 mm, not 420 x 297 mm).</summary>
    /// drawnLandscape: orientation of the drawn sheet rectangle when known (the native extent is oriented to it, review U6c
    /// F1); null = unknown, then WorkspaceOrientation orients it.
    private static bool TryReadSchDocSheetSizeMm(SCH.ISch_Document schematic, bool? drawnLandscape, out double widthMm, out double heightMm, out string styleName, out string source)
    {
        var style = SCH.ISch_DocumentHelper.GetState_SheetStyle(schematic);
        var orientation = SCH.ISch_DocumentHelper.GetState_WorkspaceOrientation(schematic);
        var unit = SCH.ISch_DocumentHelper.GetState_Unit(schematic);
        styleName = style.ToString();
        bool? declared = orientation.ToString().Contains("Portrait", StringComparison.OrdinalIgnoreCase) ? false :
            orientation.ToString().Contains("Landscape", StringComparison.OrdinalIgnoreCase) ? true : null;
        var nativeLandscape = declared ?? drawnLandscape ?? true;
        var custom = schematic.GetState_UseCustomSheet();
        int? rawX = null, rawY = null;
        try
        {
            rawX = custom ? schematic.GetState_CustomX() : schematic.GetState_SheetSizeX();
            rawY = custom ? schematic.GetState_CustomY() : schematic.GetState_SheetSizeY();
        }
        catch (Exception error) when (error is not ApiException) { /* optional native read: fall back to the style table */ }
        return SchRegionMath.ResolveSheetMm(rawX, rawY, custom, unit.ToString(), styleName, nativeLandscape, NativeUnits.CoordToMillimeters, out widthMm, out heightMm, out source, drawnLandscape ?? declared);
    }


    private static bool TryRectExtent(object rect, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (!TryReadRectNumber(rect, "X1", out var x1) || !TryReadRectNumber(rect, "X2", out var x2) || !TryReadRectNumber(rect, "Y1", out var y1) || !TryReadRectNumber(rect, "Y2", out var y2))
        {
            if (!TryReadRectNumber(rect, "Left", out x1) || !TryReadRectNumber(rect, "Right", out x2) || !TryReadRectNumber(rect, "Bottom", out y1) || !TryReadRectNumber(rect, "Top", out y2))
                return false;
        }
        width = Math.Abs(x2 - x1);
        height = Math.Abs(y2 - y1);
        return width > 0 && height > 0;
    }

    private static object RectSnapshot(object rect)
    {
        TryRectExtent(rect, out var width, out var height);
        return new
        {
            type = rect.GetType().FullName,
            x1 = OptionalRectNumber(rect, "X1") ?? OptionalRectNumber(rect, "Left"),
            y1 = OptionalRectNumber(rect, "Y1") ?? OptionalRectNumber(rect, "Bottom"),
            x2 = OptionalRectNumber(rect, "X2") ?? OptionalRectNumber(rect, "Right"),
            y2 = OptionalRectNumber(rect, "Y2") ?? OptionalRectNumber(rect, "Top"),
            width,
            height
        };
    }

    private static int? OptionalRectNumber(object rect, string name) => TryReadRectNumber(rect, name, out var value) ? value : null;

    private static bool TryReadRectNumber(object rect, string name, out int value)
    {
        value = 0;
        var type = rect.GetType();
        var field = type.GetField(name, BindingFlags.Public | BindingFlags.Instance);
        var raw = field?.GetValue(rect) ?? type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(rect);
        if (raw is null)
            return false;
        try
        {
            value = Convert.ToInt32(raw, CultureInfo.InvariantCulture);
            return true;
        }
        catch { return false; }
    }

    private static object BuildPcbPixelMapping(string path, string[] selected, int outputWidth, int outputHeight)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var board = PCB.IPCB_ServerInterfaceHelper.GetPCBBoardByPath(server, path) ?? throw new ApiException(422, "PCBDOC_NATIVE_UNAVAILABLE", path);
        var view = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        if (view.Is3D())
            throw new ApiException(422, "PIXEL_MAPPING_REQUIRES_2D", "Exact primitive-to-pixel mapping is only defined for the native 2D editor view.");
        var rows = new List<object>();
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", path);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                var id = primitive.GetState_UniqueId();
                if (!selected.Contains(id, StringComparer.Ordinal))
                    continue;
                var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangleForSelection(primitive);
                var x1 = 0;
                var y1 = 0;
                var x2 = 0;
                var y2 = 0;
                view.PCBLocationToClient(rectangle.X1, rectangle.Y1, out x1, out y1);
                view.PCBLocationToClient(rectangle.X2, rectangle.Y2, out x2, out y2);
                var left = Math.Min(x1, x2);
                var right = Math.Max(x1, x2);
                var top = Math.Min(y1, y2);
                var bottom = Math.Max(y1, y2);
                rows.Add(new
                {
                    unique_id = id,
                    object_type = ((PCB.TObjectId)primitive.Internal_GetState_ObjectID()).ToString(),
                    native_bounds_internal = new
                    {
                        rectangle.X1,
                        rectangle.Y1,
                        rectangle.X2,
                        rectangle.Y2
                    },
                    client_bounds_px = new
                    {
                        x1 = left,
                        y1 = top,
                        x2 = right,
                        y2 = bottom
                    },
                    capture_bounds_px = new
                    {
                        x1 = left,
                        y1 = top,
                        x2 = right,
                        y2 = bottom
                    }
                });
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (rows.Count != selected.Length)
            throw new ApiException(422, "PIXEL_MAPPING_INCOMPLETE", "Altium did not map every selected primitive.", new
            {
                requested = selected.Length,
                mapped = rows.Count
            });
        return new
        {
            mode = "exact-native-2d",
            coordinate_api = "IPCB_GraphicalView.PCBLocationToClient",
            bounds_api = "IPCB_Primitive.BoundingRectangleForSelection",
            native_viewport_size_px = new
            {
                width = outputWidth,
                height = outputHeight
            },
            capture_size_px = new
            {
                width = outputWidth,
                height = outputHeight
            },
            letterbox = (object?)null,
            primitives = rows,
            affine = LegacyPixelMapping(() => PcbAffineMapping(view, outputWidth, outputHeight, null, "selected-native-2d-fit")),
            authority = "native exact-resolution graphical-view transform and primitive selection bounds"
        };
    }

    /// <summary>Pixel mapping on renders that worked before it existed (selection, region/camera
    /// framing): a failed affine check is recorded in the mapping instead of failing the render.</summary>
    private static object? LegacyPixelMapping(Func<object?> mapping)
    {
        try { return mapping(); }
        catch (ApiException error) { return new { error = error.Code, source = "ApiException", message = error.Message }; }
    }

    private static object CapturePcbLayer(IClient client, string path, string sourceHash, string output, string name, PCB.IPCB_Board board, ResolvedPcbLayer resolved, int width, int height, bool force, string editor, PCB.IPCB_Primitive? framingPrimitive = null, bool renderVector = false, List<object>? vectors = null, int[]? region = null, long[]? regionNm = null, bool mapPixels = false)
    {
        using var profSpan = Prof.Span("render.capture_pcb_layer");
        SetPcbView(client, board, "2d", width, height);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var options = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(422, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "PCB system options are unavailable.");
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "PCB_LAYER_STACK_UNAVAILABLE", "PCB layer stack is unavailable.");
        var currentView = IClientHelper.GetCurrentView(client) ?? throw new ApiException(422, "EDITOR_VIEW_UNAVAILABLE", "No current PCB editor view.");
        var previousState = currentView.GetViewState();
        var previousLayer = board.Internal_GetState_CurrentLayerV7();
        // Captures exactly the layer the caller resolved (and reported in layers_resolved); never re-resolves by name.
        var canonical = resolved.Name;
        var target = resolved.V6;
        var targetLayerObject = PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject(stack, target) ?? throw new ApiException(422, "LAYER_OBJECT_UNAVAILABLE", target.ToString());
        var targetV7 = targetLayerObject.Internal_V7_LayerID() ?? throw new ApiException(422, "LAYER_ID_UNAVAILABLE", target.ToString());
        // An inner target also isolates the board's other copper layers (top/bottom are in IsolationLayers).
        var inner = !IsolationLayers.Contains(target);
        var isolationSet = inner ? IsolationLayers.Concat(StackCopperLayers(board).Select(row => row.V6)).Append(target) : IsolationLayers.Append(target);
        var isolated = isolationSet.Distinct().Select(value => { var item = PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject(stack, value) ?? throw new ApiException(422, "LAYER_OBJECT_UNAVAILABLE", value.ToString()); return new LayerVisibility(item, PCB.IPCB_LayerObject_V7Helper.GetState_IsDisplayed(item, board), value); }).ToArray();
        var previousSingle = options.GetState_SingleLayerMode();
        var previousInvisible = options.GetState_ShowInvisibleObjects();
        try
        {
            board.SetState_CurrentLayerV7(targetV7);
            System.Windows.Forms.Application.DoEvents();
            if (PCB.IPCB_BoardHelper.GetState_CurrentLayer(board) != target)
                throw new ApiException(422, "LAYER_SELECTION_FAILED", $"Requested {target}, read back {PCB.IPCB_BoardHelper.GetState_CurrentLayer(board)}.");
            options.SetState_SingleLayerMode(false);
            options.SetState_ShowInvisibleObjects(false);
            foreach (var state in isolated)
            {
                // Multi-Layer (through-hole pads, vias) stays visible on every copper target, inner ones included.
                var visible = state.V6 == target || (state.V6 == AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer") && (inner || AltiumEnum.NameOf(target) is "eV6_TopLayer" or "eV6_BottomLayer" or "eV6_MultiLayer"));
                PCB.IPCB_LayerObject_V7Helper.SetState_IsDisplayed(state.Layer, board, visible);
                if (PCB.IPCB_LayerObject_V7Helper.GetState_IsDisplayed(state.Layer, board) != visible)
                    throw new ApiException(422, "LAYER_VISIBILITY_FAILED", $"Could not set visibility for {state.V6}.");
            }
            board.SetState_CurrentLayerV7(targetV7);
            options.SetState_SingleLayerMode(true);
            board.Update_PCBGraphicalView(true, true);
            System.Windows.Forms.Application.DoEvents();
            if (!options.GetState_SingleLayerMode())
                throw new ApiException(422, "SINGLE_LAYER_ENABLE_FAILED", "Altium did not enter native single-layer mode.");
            var graphicalView = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
            string framing;
            if (region is not null)
            {
                ApplyBoundsFit2D(board, region[0], region[1], region[2], region[3], width, height);
                ZoomRegionToFit(graphicalView, region, width, height);
                framing = "pcb-region-fit";
            }
            else if (framingPrimitive is not null)
            {
                ApplyDirectFit2D(board, framingPrimitive, width, height);
                framing = "direct-fit";
            }
            else if (selectedForZoom(board))
            {
                ApplySelectedFit2D(board, width, height);
                framing = "selected-fit";
            }
            else
            {
                ApplyDirectFit2D(board, null, width, height);
                framing = "native-2d-board-fit";
            }
            var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
            DXP.IRect sourceRect = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
            DXP.IRect destinationRect = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
            // Board-stack layers carry their copper position in the file name: GND/PWR and GND PWR slug alike.
            var fileLayer = RenderLayerResolver.FileLayer(canonical, resolved.Match, resolved.CopperIndex);
            var capture = CaptureStablePcb(graphical, destinationRect, sourceRect, path, sourceHash, output, name, "2d", canonical, width, height, fileLayer: fileLayer);
            if (mapPixels)
                capture = capture with { pixel_mapping = PcbAffineMapping(graphical, width, height, regionNm, framing) };
            if (renderVector)
                (vectors ?? throw new ApiException(500, "PCB_VECTOR_RESULT_UNAVAILABLE", "The vector result collection was not supplied.")).Add(RenderPcbVector(graphical, destinationRect, sourceRect, path, sourceHash, output, name, canonical, width, height, framingPrimitive as PCB.IPCB_LibComponent));
            return capture;
        }
        finally { options.SetState_SingleLayerMode(false); foreach (var state in isolated) PCB.IPCB_LayerObject_V7Helper.SetState_IsDisplayed(state.Layer, board, state.Displayed); options.SetState_ShowInvisibleObjects(previousInvisible); options.SetState_SingleLayerMode(previousSingle); if (previousLayer is not null) board.SetState_CurrentLayerV7(previousLayer); currentView.SetViewState(previousState); board.Update_PCBGraphicalView(true, true); System.Windows.Forms.Application.DoEvents(); }
        static bool selectedForZoom(PCB.IPCB_Board value)
        {
            var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(value);
            if (iterator is null)
                return false;
            try
            {
                iterator.SetState_FilterAll();
                for (var item = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); item is not null; item = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    if (item.GetState_Selected())
                        return true;
                return false;
            }
            finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(value, ref owned); }
        }
    }

    private static void ApplySelectedFit2D(PCB.IPCB_Board board, int targetWidth, int targetHeight)
    {
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "Selected-object fit requires a PCB iterator.");
        var found = false;
        var lx = int.MaxValue;
        var ly = int.MaxValue;
        var hx = int.MinValue;
        var hy = int.MinValue;
        try
        {
            iterator.SetState_FilterAll();
            for (var item = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); item is not null; item = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (!item.GetState_Selected())
                    continue;
                found = true;
                var bounds = PCB.IPCB_PrimitiveHelper.BoundingRectangleForSelection(item);
                lx = Math.Min(lx, Math.Min(bounds.X1, bounds.X2));
                ly = Math.Min(ly, Math.Min(bounds.Y1, bounds.Y2));
                hx = Math.Max(hx, Math.Max(bounds.X1, bounds.X2));
                hy = Math.Max(hy, Math.Max(bounds.Y1, bounds.Y2));
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (!found)
            throw new ApiException(422, "PCB_SELECTED_FIT_EMPTY", "No selected primitives were available for native fitting.");
        ApplyBoundsFit2D(board, lx, ly, hx, hy, targetWidth, targetHeight);
    }

    private static object RenderPcbLib(IClient client, string path, string output, JsonElement parameters, int width, int height, bool force)
    {
        using var profSpan = Prof.Span("render.pcblib");
        var names = Strings(parameters, "components");
        var views = Strings(parameters, "views");
        var layers = Strings(parameters, "layers");
        if (views.Length == 0 && layers.Length == 0)
            views = ["2d"];
        var formats = Strings(parameters, "formats");
        if (formats.Length == 0)
            formats = ["png"];
        formats = formats.Select(value => value.Trim().ToLowerInvariant()).ToArray();
        RequireUnique(formats, "formats");
        var unsupportedFormats = formats.Where(value => value is not ("png" or "ir")).ToArray();
        if (unsupportedFormats.Length > 0)
            throw new ApiException(400, "UNSUPPORTED_RENDER_FORMAT", "Native PcbLib rendering supports png and typed vector IR. Request svg through the portable controller.", new
            {
                unsupported = unsupportedFormats
            });
        var wantsVector = formats.Contains("ir");
        RequireUnique(names, "components");
        views = views.Select(CanonicalView).ToArray();
        RequireUnique(views, "views");
        layers = layers.Select(CanonicalLayer).ToArray();
        RequireUnique(layers, "layers");
        if (wantsVector && !views.Contains("2d") && layers.Length == 0)
            throw new ApiException(400, "PCB_VECTOR_REQUIRES_2D", "PcbLib vector IR is available for the 2d view and native single-layer captures only.");
        using (Prof.Span("pcblib.open"))
        {
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCBLIB", path)
                ?? throw new ApiException(422, "PCBLIB_OPEN_FAILED", path);
            ForegroundLease.ShowDocument(client, document);
            document.Focus();
            EnsureMainWindow();
            WaitForEditor(client, "pcblib", 60000);
            RequireFocusedDocument(client, path);
        }
        var editorView = PcbEditorViewWindow(client);
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after opening PcbLib.");
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path)
            ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", "The requested PcbLib is not available by path.");
        var board = PCB.IPCB_LibraryHelper.GetState_Board(library) ?? throw new ApiException(422, "PCBLIB_BOARD_UNAVAILABLE", "PcbLib board is unavailable.");
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PcbLib graphical view.");
        GraphicalInterface.IPCBGraphicalViewInterface nativeGraphical;
        try
        {
            nativeGraphical = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_RENDER_UNAVAILABLE", graphical.GetType().FullName ?? graphical.GetType().Name, new { error = error.Message }); }
        using var display = new FullPcbDisplayScope(board);
        using var selection = new PcbLibSelectionScope(library, board);
        using var viewport = new TemporaryPcbViewport(graphical, width, height);
        var sourceWidth = width;
        var sourceHeight = height;
        DXP.IRect sourceRect = new DXP.Rect { Left = 0, Top = 0, Right = sourceWidth, Bottom = sourceHeight };
        DXP.IRect destinationRect = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
        if (names.Length == 0)
            names = Enumerable.Range(0, library.ComponentCount()).Select(index => PCB.IPCB_LibraryHelper.GetComponent(library, index)?.GetState_Pattern() ?? "").Where(value => value.Length > 0).ToArray();
        if (names.Length * (views.Length + layers.Length) > MaxCaptures)
            throw new ApiException(400, "TOO_MANY_CAPTURES", $"Maximum is {MaxCaptures}.");
        // RenderToDC is isolated from docked/floating UI, so panel traversal is
        // unnecessary for PCB library captures.
        using var panels = new PanelScope(null);
        // Every PcbLib capture is a RenderToDC frame into our own bitmap: the PCB editor's view need not repaint
        // while footprints are switched. Only that view is frozen, so the etch panel's progress bar keeps moving.
        // Thawed early before any screen copy or Altium process call (a dialog may appear).
        using var frozen = new FrozenScreenScope(editorView);
        string sourceHash;
        using (Prof.Span("pcblib.hash"))
        {
            sourceHash = HashFile(path);
            _componentHashes = LibraryStateActions.CachedComponentHashes(path, sourceHash);
        }
        var captures = new List<object>();
        var vectors = new List<object>();
        var timer = Stopwatch.StartNew();
        JobPhases.Begin();
        var totalCaptures = names.Length * (views.Length + layers.Length);
        var completedCaptures = 0;
        AutomationModule.ReportActivity("render.batch", "Starting native PcbLib render batch", 0, totalCaptures, new
        {
            component_count = names.Length,
            views,
            layers,
            path,
            restart_safe = false
        });
        var twoDCaptures = new Dictionary<string, PendingCapture>(StringComparer.OrdinalIgnoreCase);
        var twoDFrames = new Dictionary<string, CameraPose>(StringComparer.OrdinalIgnoreCase);
        Interlocked.Exchange(ref verifyNextDeferredEncode, 1);   // the batch's first deferred PNG is checked both ways
        var componentBounds = new Dictionary<string, ComponentBounds3D>(StringComparer.OrdinalIgnoreCase);
        if (views.Any(value => value != "2d"))
        {
            EnsurePcb2D(client, board);
            foreach (var name in names)
            {
                var component = SelectFootprint(library, name, selection);
                selection.ClearActive(component);
                var bounds = ReadComponentBounds3D(component);
                ApplyLibraryFit2D(board, bounds, width, height);
                PrepareVerifiedPixelFit2D(graphical, nativeGraphical, destinationRect, sourceRect, width, height);
                twoDFrames[name] = ReadCameraPose(graphical, "2d");
                componentBounds[name] = bounds;
            }
        }
        // Render view-major and apply typed camera states/extents directly. No
        // animated editor command is used by this path.
        foreach (var view in views)
        {
            var pending = new List<string>();
            foreach (var name in names)
            {
                if (!force && TryCachedCapture(sourceHash, output, name, 0, view, null, width, height, out var cached))
                {
                    captures.Add(cached);
                    completedCaptures++;
                    if (view == "2d")
                    {
                        twoDCaptures[name] = new PendingCapture(cached, null);
                        if (wantsVector)
                        {
                            EnsurePcb2D(client, board);
                            var component = SelectFootprint(library, name, selection);
                            selection.ClearActive(component);
                            ApplyLibraryFit2D(board, ReadComponentBounds3D(component), width, height);
                            PrepareVerifiedPixelFit2D(graphical, nativeGraphical, destinationRect, sourceRect, width, height);
                            vectors.Add(RenderPcbVector(graphical, destinationRect, sourceRect, path, sourceHash, output, name, null, width, height, component));
                        }
                    }
                    AutomationModule.ReportActivity("render.cache", $"Reused {name} {view} ({completedCaptures}/{totalCaptures})", completedCaptures, totalCaptures, new
                    {
                        component = name,
                        view,
                        cache = "hit",
                        restart_safe = true
                    });
                }
                else
                    pending.Add(name);
            }
            if (pending.Count == 0)
                continue;
            if (view == "2d")
            {
                EnsurePcb2D(client, board);
                foreach (var name in pending)
                {
                    AutomationModule.ReportActivity("render.capture", $"Rendering {name} {view} ({completedCaptures + 1}/{totalCaptures})", completedCaptures, totalCaptures, new
                    {
                        component = name,
                        view,
                        camera_mode = "native-direct",
                        restart_safe = false
                    });
                    JobPhases.Restart();
                    var component = SelectFootprint(library, name, selection);
                    JobPhases.Mark("render2d.select");
                    selection.ClearActive(component);
                    ApplyLibraryFit2D(board, componentBounds.TryGetValue(name, out var known) ? known : ReadComponentBounds3D(component), width, height);
                    JobPhases.Mark("render2d.fit");
                    var seed = PrepareVerifiedPixelFit2D(graphical, nativeGraphical, destinationRect, sourceRect, width, height);
                    JobPhases.Mark("render2d.pixel_fit");
                    twoDFrames[name] = ReadCameraPose(graphical, "2d");
                    var camera = CameraState(graphical, view, false, 0, "verified-native-2d-frame");
                    var capture = CaptureStablePcbPending(graphical, destinationRect, sourceRect, path, sourceHash, output, name, view, null, width, height, camera, null, seed, deferEncode: true);
                    JobPhases.Mark("render2d.capture");
                    captures.Add(capture);   // joined before the job answers
                    twoDCaptures[name] = capture;
                    if (wantsVector)
                        vectors.Add(RenderPcbVector(graphical, destinationRect, sourceRect, path, sourceHash, output, name, null, width, height, component));
                    completedCaptures++;
                    AutomationModule.ReportActivity("render.capture", $"Rendered {name} {view} ({completedCaptures}/{totalCaptures})", completedCaptures, totalCaptures, new
                    {
                        component = name,
                        view,
                        camera_mode = "native-direct",
                        restart_safe = false
                    });
                }
                continue;
            }
            var orientation = CanonicalOrientation(view);
            for (var index = 0; index < pending.Count; index++)
            {
                var name = pending[index];
                AutomationModule.ReportActivity("render.capture", $"Rendering {name} {view} ({completedCaptures + 1}/{totalCaptures})", completedCaptures, totalCaptures, new
                {
                    component = name,
                    view,
                    camera_mode = "native-direct",
                    restart_safe = false
                });
                var component = SelectFootprint(library, name, selection);
                selection.ClearActive(component);
                var seed = ApplyDirectCamera(board, orientation, view, twoDFrames[name], componentBounds[name], sourceWidth / (double)sourceHeight, destinationRect, sourceRect, width, height);
                var camera = CameraState(graphical, view, false, view == "top" ? 0 : 0.10, view == "top" ? "exact-native-2d-frame" : "native-render-verified-3d-fit");
                var capture = CaptureStablePcbPending(graphical, destinationRect, sourceRect, path, sourceHash, output, name, view, null, width, height, camera, null, seed, deferEncode: true);
                captures.Add(capture);   // joined before the job answers
                completedCaptures++;
                if (twoDCaptures.TryGetValue(name, out var twoDCapture) && SameImage(twoDCapture, capture))
                    throw new ApiException(422, "RENDER_VIEW_UNCHANGED", $"{name} {view} is pixel-identical to 2D; direct camera transition was rejected.");
                AutomationModule.ReportActivity("render.capture", $"Rendered {name} {view} ({completedCaptures}/{totalCaptures})", completedCaptures, totalCaptures, new
                {
                    component = name,
                    view,
                    camera_mode = "native-direct",
                    restart_safe = false
                });
            }
        }
        // Layer isolation remains native and transactional. It is uncommon in
        // full galleries, while its exact visibility restoration is more
        // important than sharing state across library components.
        // The library board's stack does not change between footprints: resolve the (already canonical,
        // fixed-name) layer set once, on the first uncached capture, so all-cached runs never touch the stack.
        ResolvedPcbLayer[]? resolvedLibraryLayers = null;
        foreach (var name in names)
            for (var layerIndex = 0; layerIndex < layers.Length; layerIndex++)
            {
                var layer = layers[layerIndex];
                if (!force && !wantsVector && TryCachedCapture(sourceHash, output, name, 0, "2d", CanonicalLayer(layer), width, height, out var cached))
                {
                    captures.Add(cached);
                    completedCaptures++;
                    continue;
                }
                var component = SelectFootprint(library, name, selection);
                selection.ClearActive(component);
                AutomationModule.ReportActivity("render.capture", $"Rendering {name} {layer} ({completedCaptures + 1}/{totalCaptures})", completedCaptures, totalCaptures, new
                {
                    component = name,
                    view = "2d",
                    layer,
                    restart_safe = false
                });
                resolvedLibraryLayers ??= ResolveRequestedLayers(board, layers);
                captures.Add(CapturePcbLayer(client, path, sourceHash, output, name, board, resolvedLibraryLayers[layerIndex], width, height, true, "pcblib", component, wantsVector, vectors));
                completedCaptures++;
                AutomationModule.ReportActivity("render.capture", $"Rendered {name} {layer} ({completedCaptures}/{totalCaptures})", completedCaptures, totalCaptures, new
                {
                    component = name,
                    view = "2d",
                    layer,
                    restart_safe = false
                });
            }
        // Every PNG encoded and hashed (their writes are flushed before the job answers); an encode error fails here.
        try
        {
            for (var index = 0; index < captures.Count; index++)
                if (captures[index] is PendingCapture pending)
                    captures[index] = pending.Join();
        }
        catch
        {
            // Drain the lanes and clear their recorded failure (this job reports it), so no later job inherits it.
            try { RenderOutputWrites.Flush(); }
            catch (Exception) { }
            throw;
        }
        timer.Stop();
        AutomationModule.ReportActivity("render.complete", "Native PcbLib render batch complete", completedCaptures, totalCaptures, new
        {
            component_count = names.Length,
            restart_safe = true
        });
        return new
        {
            status = "succeeded",
            kind = "PcbLib",
            path,
            source_sha256 = sourceHash,
            capture_count = captures.Count,
            vector_count = vectors.Count,
            formats,
            elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3),
            timings_ms = JobPhases.Take(),
            captures,
            vectors,
            schedule = "view-major",
            camera_mode = "native direct state; one zero-duration 3D initialization per batch",
            capture_backend = "IPCB_GraphicalView.RenderToDC",
            vector_backend = wantsVector ? "typed IPCB_LibComponent primitive IR" : null,
            cache_version = RenderCacheVersion,
            layer_render_mode = "Altium configured native Single-Layer Mode with typed current-layer/visibility gates",
            authority = "typed IPCB_Library selection + Altium exact-resolution native graphical renderer"
        };
    }

    /// <summary>
    /// Batched renders of one footprint in several in-memory states (LLM-in-the-loop model preview):
    /// document focus, display/selection/viewport scopes and panel handling happen once, then each
    /// state is applied and every requested view captured with the same native fit and capture path
    /// as <see cref="RenderPcbLib"/>. Nothing is saved; captures land in <c>output/&lt;state id&gt;</c>.
    /// </summary>
    /// <summary>A zoom window: <paramref name="Center"/> in footprint mm on the view's two screen axes
    /// (top/bottom: x,y; front: x,height; right: y,height) and the visible width in mm.</summary>
    internal sealed record ZoomWindow(string Name, string View, double[] Center, double SpanMm);

    internal static List<(string Id, JsonArray Captures)> RenderPcbLibStates(IClient client, string path, string output, string name, string[] views,
        int width, int height, IReadOnlyList<(string Id, Action Apply)> states, bool freezeScreen = false, IReadOnlyList<ZoomWindow>? zooms = null)
    {
        using var profSpan = Prof.Span("render.pcblib_states");
        zooms ??= [];
        using (Prof.Span("pcblib.open"))
        {
            var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "PCBLIB", path)
                ?? throw new ApiException(422, "PCBLIB_OPEN_FAILED", path);
            ForegroundLease.ShowDocument(client, document);
            document.Focus();
            EnsureMainWindow();
            WaitForEditor(client, "pcblib", 60000);
            RequireFocusedDocument(client, path);
        }
        var editorView = freezeScreen ? PcbEditorViewWindow(client) : IntPtr.Zero;
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable after opening PcbLib.");
        var library = PCB.IPCB_ServerInterfaceHelper.GetPCBLibraryByPath(server, path)
            ?? throw new ApiException(422, "PCBLIB_NOT_AVAILABLE_BY_PATH", "The requested PcbLib is not available by path.");
        var board = PCB.IPCB_LibraryHelper.GetState_Board(library) ?? throw new ApiException(422, "PCBLIB_BOARD_UNAVAILABLE", "PcbLib board is unavailable.");
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PcbLib graphical view.");
        var nativeGraphical = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        using var display = new FullPcbDisplayScope(board);
        using var selection = new PcbLibSelectionScope(library, board);
        using var viewport = new TemporaryPcbViewport(graphical, width, height);
        using var panels = new PanelScope(null);
        using var frozen = freezeScreen ? new FrozenScreenScope(editorView) : null;   // the PCB view only: the etch panel keeps painting
        DXP.IRect sourceRect = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
        DXP.IRect destinationRect = new DXP.Rect { Left = 0, Top = 0, Right = width, Bottom = height };
        string sourceHash;
        using (Prof.Span("pcblib.hash"))
            sourceHash = HashFile(path);
        var total = states.Count * (views.Length + zooms.Count);
        var done = 0;
        var captures = states.ToDictionary(state => state.Id, _ => new JsonArray(), StringComparer.Ordinal);
        void Capture(string id, string view, object camera, string? zoom = null, object? zoomWindow = null, string? seed = null)
        {
            var directory = Path.Combine(output, id);
            Directory.CreateDirectory(directory);
            var capture = CaptureStablePcb(graphical, destinationRect, sourceRect, path, sourceHash, directory, zoom is null ? name : name + "-" + zoom, view, null, width, height, camera, seedFrameHash: seed);
            captures[id].Add(new JsonObject { ["view"] = view, ["zoom"] = zoom, ["path"] = capture.path, ["sha256"] = capture.sha256, ["width"] = width, ["height"] = height, ["camera"] = JsonSerializer.SerializeToNode(camera, JsonOptions.Default), ["zoom_window"] = zoomWindow is null ? null : JsonSerializer.SerializeToNode(zoomWindow, JsonOptions.Default) });
            AutomationModule.ReportActivity("render.capture", $"Rendered {id} {view} ({++done}/{total})", done, total, new { state = id, view, restart_safe = false });
        }
        // Pass A, 2D canvas: per state apply, fit, remember the frame/bounds the 3D cameras need,
        // and capture the 2d view. Pass B: one switch to 3D, then state-major: each state is applied
        // once and all its views captured (view-major applied every state once per view).
        var frames = new Dictionary<string, (CameraPose Frame, ComponentBounds3D Bounds)>(StringComparer.Ordinal);
        // The 2D pixel fit runs for every state, 2d capture or not: the 3D cameras start from its frame, which keeps
        // their framing (skipping it left top and front views clearly smaller).
        EnsurePcb2D(client, board);
        foreach (var (id, apply) in states)
        {
            using (Prof.Span("model.live_apply"))
                apply();
            var component = SelectFootprint(library, name, selection);
            selection.ClearActive(component);
            var bounds = ReadComponentBounds3D(component);
            ApplyLibraryFit2D(board, bounds, width, height);
            var seed = PrepareVerifiedPixelFit2D(graphical, nativeGraphical, destinationRect, sourceRect, width, height);
            frames[id] = (ReadCameraPose(graphical, "2d"), bounds);
            if (views.Contains("2d"))
                Capture(id, "2d", CameraState(graphical, "2d", false, 0, "verified-native-2d-frame"), seed: seed);
        }
        var originX = board.GetState_XOrigin();
        var originY = board.GetState_YOrigin();
        const double internalPerMm = 10000 / 0.0254;
        var threeDViews = views.Where(value => value != "2d").Concat(zooms.Select(zoom => zoom.View)).ToArray();
        foreach (var (stateIndex, stateViews) in RenderSchedule.StateMajor(states.Count, threeDViews))
        {
            var (id, apply) = states[stateIndex];
            using (Prof.Span("model.live_apply"))
                apply();
            var component = SelectFootprint(library, name, selection);
            selection.ClearActive(component);
            foreach (var view in stateViews)
            {
                var orientation = CanonicalOrientation(view);
                var windows = zooms.Where(zoom => zoom.View == view).ToArray();
                var seed = ApplyDirectCamera(board, orientation, view, frames[id].Frame, frames[id].Bounds, width / (double)height, destinationRect, sourceRect, width, height);
                if (views.Contains(view))
                {
                    Capture(id, view, CameraState(graphical, view, false, view == "top" ? 0 : 0.10, view == "top" ? "exact-native-2d-frame" : "native-render-verified-3d-fit"), seed: seed);
                }
                foreach (var window in windows)
                {
                    // Same orientation, camera moved onto the window centre with zoom = pixels per internal unit.
                    var fitted = ReadCameraPose(graphical, view);
                    var (a, b) = (window.Center[0] * internalPerMm, window.Center[1] * internalPerMm);
                    var (lookX, lookY, lookZ) = view switch
                    {
                        "top" or "bottom" => (originX + a, originY + b, (double)fitted.LookZ),
                        "front" => (originX + a, (double)fitted.LookY, -b),
                        "right" => ((double)fitted.LookX, originY + a, -b),
                        _ => throw new ApiException(400, "ZOOM_VIEW_UNSUPPORTED", view)
                    };
                    var requestedZoom = width / (window.SpanMm * internalPerMm);
                    var effectiveZoom = requestedZoom;
                    if (view is "top" or "bottom")
                    {
                        graphical.SetState_Camera((float)lookX, (float)lookY, (float)lookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, requestedZoom);
                        graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
                        System.Windows.Forms.Application.DoEvents();
                        Capture(id, view, CameraState(graphical, view, false, 0, "zoom-window"), window.Name, new
                        {
                            requested_center_mm = window.Center,
                            requested_span_mm = window.SpanMm,
                            effective_span_mm = window.SpanMm,
                            requested_zoom = requestedZoom,
                            effective_zoom = requestedZoom,
                            native_clip_backoff_steps = 0
                        });
                        continue;
                    }
                    PixelBounds? foreground = null;
                    var backoffSteps = 0;
                    for (; backoffSteps <= 4 && foreground is null; backoffSteps++)
                    {
                        graphical.SetState_Camera((float)lookX, (float)lookY, (float)lookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, effectiveZoom);
                        graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
                        System.Windows.Forms.Application.DoEvents();
                        // AD26 can return an all-white front/right RenderToDC frame above a
                        // view-specific zoom threshold even though the same camera centre and a
                        // slightly wider orthographic span are valid. FOV, view depth, axis sign,
                        // projection reset, PrepareTo3D and a wider temporary viewport do not
                        // change that threshold. Retry transient empty frames at the same zoom,
                        // then back off only the zoom while preserving the requested centre.
                        for (var settle = 0; settle < 3 && foreground is null; settle++)
                        {
                            using var probe = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
                            try { foreground = FindRenderedObjectBounds(probe); }
                            catch (ApiException error) when (error.Code == "PCB_RENDER_OBJECT_NOT_FOUND")
                            {
                                if (settle < 2)
                                    Pump(50 * (settle + 1));
                            }
                        }
                        if (foreground is null)
                            effectiveZoom *= 0.75;
                    }
                    if (foreground is null)
                        throw new ApiException(422, "PCB_ZOOM_WINDOW_OBJECT_NOT_FOUND", window.Name, new
                        {
                            view,
                            requested_span_mm = window.SpanMm,
                            requested_zoom = requestedZoom,
                            attempts = 5
                        });
                    // The loop increments after its successful body as well.
                    backoffSteps--;
                    var effectiveSpanMm = width / (effectiveZoom * internalPerMm);
                    Capture(id, view, CameraState(graphical, view, false, 0, backoffSteps == 0 ? "zoom-window" : "zoom-window-native-clip-backoff"), window.Name, new
                    {
                        requested_center_mm = window.Center,
                        requested_span_mm = window.SpanMm,
                        effective_span_mm = effectiveSpanMm,
                        requested_zoom = requestedZoom,
                        effective_zoom = effectiveZoom,
                        native_clip_backoff_steps = backoffSteps,
                        foreground_bounds_px = foreground
                    });
                }
            }
        }
        var results = states.Select(state => (state.Id, captures[state.Id])).ToList();
        return results;
    }

    // Stop the PCB editor's view window from repainting while a batch renders (model preview since 2026-09-27,
    // library render since 1.8.0; until 1.8.0 the whole main window, which also froze the etch panel's progress).
    // RenderToDC draws the camera state into our own bitmap, so the screen need not follow. Never held
    // across a screen-copy capture or an Altium process call (a dialog may appear): those thaw it early via
    // ThawActive, for the rest of the batch.
    private sealed class FrozenScreenScope : IDisposable
    {
        private const int SetRedraw = 0x000B;
        private static FrozenScreenScope? active;
        private IntPtr _window;
        public FrozenScreenScope(IntPtr window)
        {
            _window = window;
            if (_window == IntPtr.Zero)
                return;
            SendMessage(_window, SetRedraw, IntPtr.Zero, IntPtr.Zero);
            active = this;
        }
        /// <summary>Repaint again now (idempotent); true when a frozen scope was active.</summary>
        public static bool ThawActive()
        {
            var scope = active;
            scope?.Dispose();
            return scope is not null;
        }
        public void Dispose()
        {
            if (_window == IntPtr.Zero)
                return;
            var window = _window;
            _window = IntPtr.Zero;
            if (ReferenceEquals(active, this))
                active = null;
            using var profSpan = Prof.Span("render.screen_thaw");
            SendMessage(window, SetRedraw, (IntPtr)1, IntPtr.Zero);
            RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, 0x0001 | 0x0004 | 0x0080 | 0x0400);   // invalidate | erase | allchildren | frame
        }
        [DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr window, int message, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr window, IntPtr update, IntPtr region, uint flags);
    }

    // The selection scope, when given, records the footprint's selection state before Altium makes it current.
    private static PCB.IPCB_LibComponent SelectFootprint(PCB.IPCB_Library library, string name, PcbLibSelectionScope? selection = null)
    {
        using var profSpan = Prof.Span("pcblib.select_footprint");
        PCB.IPCB_LibComponent component;
        using (Prof.Span("pcblib.select", "get_component"))
            component = PCB.IPCB_LibraryHelper.GetComponentByName(library, name) ?? throw new ApiException(404, "FOOTPRINT_NOT_FOUND", name);
        selection?.Remember(component);
        using (Prof.Span("pcblib.select", "set_current"))
            PCB.IPCB_LibraryHelper.SetState_CurrentComponent(library, component);
        using (Prof.Span("pcblib.select", "set_board"))
            library.SetBoardToComponentByName(name);
        using (Prof.Span("pcblib.select", "refresh_view"))
            library.RefreshView();
        var current = PCB.IPCB_LibraryHelper.GetState_CurrentComponent(library);
        if (current is null || !string.Equals(current.GetState_Pattern(), name, StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "FOOTPRINT_SELECTION_FAILED", name, new
            {
                actual = current?.GetState_Pattern()
            });
        return component;
    }

    // Selecting a PcbLib component can leave child primitives highlighted.
    // RenderToDC faithfully paints that editor-only state, which makes the
    // native bitmap disagree with the primitive IR. Snapshot and clear the
    // selection of each footprint the render visits (before Altium makes it
    // current), then restore the operator's state. Only footprints the render
    // shows are touched, a primitive is written only when its state must
    // change, and the view is refreshed only after a real change.
    private sealed class PcbLibSelectionScope : IDisposable
    {
        private readonly PCB.IPCB_Board board;
        private readonly SelectionLedger<PCB.IPCB_Primitive> ledger = new();
        private readonly HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        private bool open = true;
        private static readonly Func<PCB.IPCB_Primitive, bool> IsSelected = primitive => primitive.GetState_Selected();
        private static readonly Action<PCB.IPCB_Primitive, bool> SetSelected = (primitive, value) => primitive.SetState_Selected(value);
        public PcbLibSelectionScope(PCB.IPCB_Library library, PCB.IPCB_Board board)
        {
            _ = library;
            this.board = board;
        }
        // First visit of a footprint: remember the container's state (it is cleared later by ClearActive, after
        // Altium made it current) and clear the selected children now, remembering them for the restore.
        public void Remember(PCB.IPCB_LibComponent component)
        {
            if (!visited.Add(component.GetState_Pattern() ?? ""))
                return;
            using var profSpan = Prof.Span("pcblib.selection_remember");
            var container = (PCB.IPCB_Primitive)(object)component;
            ledger.Remember(container, IsSelected, SetSelected, false);
            VisitChildren(component, primitive => ledger.Remember(primitive, IsSelected, SetSelected, true));
        }
        public void ClearActive(PCB.IPCB_LibComponent component)
        {
            // The library's current-component state, not editor selection, is
            // the semantic render target.  Keeping the component selected
            // makes RenderToDC paint Altium's large selection frame; that UI
            // chrome corrupts native bounds and the typed-IR SVG fit for
            // asymmetric footprints.  Clear both the container and children
            // after SetBoardToComponentByName/RefreshView has made it current.
            using var profSpan = Prof.Span("pcblib.clear_active");
            // The container is always written (one call); the view is refreshed only when something changed.
            var changed = component.GetState_Selected();
            component.SetState_Selected(false);
            VisitChildren(component, primitive => changed |= ledger.ClearIfSelected(primitive, IsSelected, SetSelected));
            if (changed)
                Refresh();
        }
        public void Dispose()
        {
            if (!open)
                return;
            open = false;
            using var profSpan = Prof.Span("pcblib.selection_restore");
            if (ledger.Restore(IsSelected, SetSelected) > 0)
                Refresh();
        }
        private static void VisitChildren(PCB.IPCB_LibComponent component, Action<PCB.IPCB_Primitive> action)
        {
            var group = (PCB.IPCB_Group)component;
            var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
            if (iterator is null)
                return;
            try
            {
                iterator.SetState_FilterAll();
                for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
                    action(primitive);
            }
            finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        }
        private void Refresh()
        {
            using var profSpan = Prof.Span("pcblib.view_update");
            board.Update_PCBGraphicalView(true, true);
            System.Windows.Forms.Application.DoEvents();
        }
    }

    private static CameraOrientation CanonicalOrientation(string view) => view switch
    {
        "top" => new(0f, 0f, 0f, 1f, 0f, 1f, 0f),
        // AD26's PcbLib RenderToDC display list becomes empty for the
        // mathematically equivalent 180-degree X quaternion.  Rotate around Y
        // instead: the camera still looks along +Z from below, while the
        // native renderer retains the component display list.  The deliberate
        // X reversal is the normal physical underside view.
        "bottom" => new(0f, 1f, 0f, 0f, 0f, 1f, 0f),
        "front" => new(-0.7071068f, 0f, 0f, 0.7071067f, 0f, 0f, -1f),
        "back" => new(0.70710677f, 0f, 0f, 0.70710677f, 0f, 0f, 1f),
        "left" => new(0f, 0.70710677f, 0f, 0.70710677f, 0f, 1f, 0f),
        "right" => new(0f, -0.70710677f, 0f, 0.70710677f, 0f, 1f, 0f),
        "isometric" => new(-0.37506998f, 0.37507287f, -0.37506792f, 0.7602413f, 0.28893486f, 0.4372958f, -0.85163903f),
        _ => throw new ApiException(400, "UNKNOWN_VIEW", view)
    };

    private static void EnsurePcb2D(IClient client, PCB.IPCB_Board board)
    {
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        GraphicalInterface.IPCBGraphicalViewInterface native;
        try
        {
            native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", graphical.GetType().FullName ?? graphical.GetType().Name, new { error = error.Message }); }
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
                RunProcess(client, "PCB:SwitchTo2D", "");
                for (var attempt = 0; attempt < 200 && graphical.Is3D(); attempt++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(5);
                }
            }
            finally { api.SetPrefAnimationSpeed(previousSpeed); }
        }
        if (graphical.Is3D())
            throw new ApiException(422, "PCB_DIRECT_2D_FAILED", "Altium rejected the animation-free 2D state change.");
        ApplyPcbRenderProfile(board, native, false);
    }

    private static void ApplyDirectFit2D(PCB.IPCB_Board board, PCB.IPCB_Primitive? component = null, int targetWidth = 0, int targetHeight = 0)
    {
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        if (graphical.Is3D())
            throw new ApiException(422, "PCB_DIRECT_2D_FAILED", "The PcbLib graphical view is still in 3D.");
        if (component is null)
        {
            if (targetWidth > 0 && targetHeight > 0)
            {
                var boardBounds = ReadBoardOutlineBounds(board);
                ApplyBoundsFit2D(board, (int)boardBounds.MinX, (int)boardBounds.MinY, (int)boardBounds.MaxX, (int)boardBounds.MaxY, targetWidth, targetHeight);
            }
            else
                ApplyNativeExtents(graphical, null, "2d");
            return;
        }
        var bounds = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting(component);
        ApplyBoundsFit2D(board, bounds.X1, bounds.Y1, bounds.X2, bounds.Y2, targetWidth, targetHeight);
    }

    // PcbLib footprint fit: the component's paint bounds united with its 3D bodies' XY bounds, so an overhanging
    // body does not push the one-frame pixel fit into its fallback.
    // Then zoom about the bounds' centre so they fill the share of the image the pixel fit gives (FitMargins.OneFrameFill),
    // so the one-frame fit frames like the refit did; the pixel margin check and the fallback still decide.
    private static void ApplyLibraryFit2D(PCB.IPCB_Board board, ComponentBounds3D bounds, int targetWidth, int targetHeight)
    {
        int lx = (int)Math.Floor(bounds.MinX), ly = (int)Math.Floor(bounds.MinY), hx = (int)Math.Ceiling(bounds.MaxX), hy = (int)Math.Ceiling(bounds.MaxY);
        ApplyBoundsFit2D(board, lx, ly, hx, hy, targetWidth, targetHeight);
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        var native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        native.PCBLocationToClient(lx, ly, out var x1, out var y1);
        native.PCBLocationToClient(hx, hy, out var x2, out var y2);
        var width = targetWidth > 0 ? targetWidth : native.GraphicalViewForm_ClientWidth();
        var height = targetHeight > 0 ? targetHeight : native.GraphicalViewForm_ClientHeight();
        var scale = FitMargins.OneFrameScale(Math.Abs(x2 - x1), Math.Abs(y2 - y1), width, height);
        if (Math.Abs(scale - 1) < 0.005)
            return;
        var current = ReadCameraPose(graphical, "2d");
        graphical.SetState_Camera((lx + hx) / 2f, (ly + hy) / 2f, current.LookZ, current.QuatX, current.QuatY, current.QuatZ, current.QuatW, current.Zoom * scale);
        System.Windows.Forms.Application.DoEvents();
    }

    private static void ApplyBoundsFit2D(PCB.IPCB_Board board, int x1Bounds, int y1Bounds, int x2Bounds, int y2Bounds, int targetWidth, int targetHeight)
    {
        using var profSpan = Prof.Span("render.fit2d_bounds");
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        if (graphical.Is3D())
            throw new ApiException(422, "PCB_DIRECT_2D_FAILED", "The PCB graphical view is still in 3D.");
        GraphicalInterface.IPCBGraphicalViewInterface native;
        try
        {
            native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", graphical.GetType().FullName ?? graphical.GetType().Name, new { error = error.Message }); }
        var lx = x1Bounds;
        var ly = y1Bounds;
        var hx = x2Bounds;
        var hy = y2Bounds;
        if (hx < lx)
            (lx, hx) = (hx, lx);
        if (hy < ly)
            (ly, hy) = (hy, ly);
        var padX = Math.Max(1, (hx - lx) * 15 / 100);
        var padY = Math.Max(1, (hy - ly) * 15 / 100);
        native.ZoomOnRect(lx - padX, ly - padY, hx + padX, hy + padY, false, true);
        System.Windows.Forms.Application.DoEvents();
        native.PCBLocationToClient(lx, ly, out var x1, out var y1);
        native.PCBLocationToClient(hx, hy, out var x2, out var y2);
        var left = Math.Min(x1, x2);
        var right = Math.Max(x1, x2);
        var top = Math.Min(y1, y2);
        var bottom = Math.Max(y1, y2);
        var clientWidth = targetWidth > 0 ? targetWidth : native.GraphicalViewForm_ClientWidth();
        var clientHeight = targetHeight > 0 ? targetHeight : native.GraphicalViewForm_ClientHeight();
        var marginX = Math.Max(8, clientWidth * 4 / 100);
        var marginY = Math.Max(8, clientHeight * 4 / 100);
        if (left < marginX || right > clientWidth - marginX || top < marginY || bottom > clientHeight - marginY)
        {
            var contentWidth = Math.Max(1, right - left);
            var contentHeight = Math.Max(1, bottom - top);
            var scale = Math.Min((clientWidth - 2d * marginX) / contentWidth, (clientHeight - 2d * marginY) / contentHeight) * 0.98;
            var current = ReadCameraPose(graphical, "2d");
            var centerX = (lx + hx) / 2f;
            var centerY = (ly + hy) / 2f;
            graphical.SetState_Camera(centerX, centerY, current.LookZ, current.QuatX, current.QuatY, current.QuatZ, current.QuatW, current.Zoom * Math.Min(1d, scale));
            System.Windows.Forms.Application.DoEvents();
            native.PCBLocationToClient(lx, ly, out x1, out y1);
            native.PCBLocationToClient(hx, hy, out x2, out y2);
            left = Math.Min(x1, x2);
            right = Math.Max(x1, x2);
            top = Math.Min(y1, y2);
            bottom = Math.Max(y1, y2);
        }
        if (left < marginX || right > clientWidth - marginX || top < marginY || bottom > clientHeight - marginY)
            throw new ApiException(422, "PCB_RENDER_FRAMING_FAILED", "Altium's non-animated 2D fit did not leave the required safety margin.", new
            {
                component_bounds = new
                {
                    lx,
                    ly,
                    hx,
                    hy
                },
                client_bounds = new
                {
                    left,
                    top,
                    right,
                    bottom
                },
                client_size = new
                {
                    width = clientWidth,
                    height = clientHeight
                },
                required_margin_px = new
                {
                    x = marginX,
                    y = marginY
                }
            });
    }

    // Returns the equality hash of the verified fit's last frame when the camera was left untouched after it.
    private static string? ApplyDirectCamera(PCB.IPCB_Board board, CameraOrientation orientation, string view, CameraPose twoDFrame, ComponentBounds3D bounds, double aspectRatio, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height, bool verifyPixelFit = true, double initialScale = 0.22)
    {
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        GraphicalInterface.IPCBGraphicalViewInterface nativeCamera;
        try
        {
            nativeCamera = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", graphical.GetType().FullName ?? graphical.GetType().Name, new { error = error.Message }); }
        EnsurePcb3D(graphical, nativeCamera);
        ApplyPcbRenderProfile(board, nativeCamera, true);
        ApplyProjection(nativeCamera, view);
        string? seed = null;
        if (view == "top")
        {
            var current = ReadCameraPose(graphical, view);
            graphical.SetState_Camera(twoDFrame.LookX, twoDFrame.LookY, current.LookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, twoDFrame.Zoom);
            graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
            System.Windows.Forms.Application.DoEvents();
            var framed = ReadCameraPose(graphical, view);
            var tolerance = Math.Max(1e-10, Math.Abs(twoDFrame.Zoom) * 1e-4);
            if (Math.Abs(framed.LookX - twoDFrame.LookX) > 1f || Math.Abs(framed.LookY - twoDFrame.LookY) > 1f || Math.Abs(framed.Zoom - twoDFrame.Zoom) > tolerance)
                throw new ApiException(422, "PCB_TOP_FRAME_READBACK_FAILED", "The 3D top view did not preserve the validated 2D footprint frame.", new
                {
                    requested = twoDFrame,
                    actual = framed,
                    zoom_tolerance = tolerance
                });
        }
        else
        {
            ApplyBoundsFit3D(graphical, orientation, view, twoDFrame, bounds, aspectRatio, initialScale);
            if (verifyPixelFit)
                seed = ApplyVerifiedPixelFit(graphical, nativeCamera, orientation, view, destinationRect, sourceRect, width, height, bounds);
        }
        var actual = ReadCameraPose(graphical, view);
        var dot = Math.Abs(actual.QuatX * orientation.QuatX + actual.QuatY * orientation.QuatY + actual.QuatZ * orientation.QuatZ + actual.QuatW * orientation.QuatW);
        if (dot < 0.999f)
            throw new ApiException(422, "PCB_DIRECT_CAMERA_READBACK_FAILED", view, new
            {
                quaternion_dot = dot
            });
        return seed;
    }

    private static ComponentBounds3D ReadComponentBounds3D(PCB.IPCB_LibComponent component)
    {
        var painting = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting(component);
        double minX = Math.Min(painting.X1, painting.X2), minY = Math.Min(painting.Y1, painting.Y2), maxX = Math.Max(painting.X1, painting.X2), maxY = Math.Max(painting.Y1, painting.Y2), minZ = 0, maxZ = 0;
        var group = (PCB.IPCB_Group)component;
        var iterator = PCB.IPCB_GroupHelper.GroupIterator_Create(group);
        if (iterator is null)
            return new(minX, minY, minZ, maxX, maxY, maxZ);
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                    continue;
                var body = (PCB.IPCB_ComponentBody)primitive;
                var bodyRect = PCB.IPCB_PrimitiveHelper.BoundingRectangle(body);
                minX = Math.Min(minX, Math.Min(bodyRect.X1, bodyRect.X2));
                minY = Math.Min(minY, Math.Min(bodyRect.Y1, bodyRect.Y2));
                maxX = Math.Max(maxX, Math.Max(bodyRect.X1, bodyRect.X2));
                maxY = Math.Max(maxY, Math.Max(bodyRect.Y1, bodyRect.Y2));
                var z0 = body.GetStandoffHeight();
                var z1 = z0 + body.GetOverallHeight();
                minZ = Math.Min(minZ, Math.Min(z0, z1));
                maxZ = Math.Max(maxZ, Math.Max(z0, z1));
            }
        }
        finally { var owned = iterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(group, ref owned); }
        return new(minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static ComponentBounds3D ReadSelectedBounds3D(PCB.IPCB_Board board, IReadOnlyCollection<string> selectedUniqueIds)
    {
        var selected = new HashSet<string>(selectedUniqueIds, StringComparer.Ordinal);
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity, minZ = 0, maxX = double.NegativeInfinity, maxY = double.NegativeInfinity, maxZ = 0;
        var found = false;
        void Include(PCB.IPCB_Primitive primitive)
        {
            var rectangle = PCB.IPCB_PrimitiveHelper.BoundingRectangleForPainting(primitive);
            found = true;
            minX = Math.Min(minX, Math.Min(rectangle.X1, rectangle.X2));
            minY = Math.Min(minY, Math.Min(rectangle.Y1, rectangle.Y2));
            maxX = Math.Max(maxX, Math.Max(rectangle.X1, rectangle.X2));
            maxY = Math.Max(maxY, Math.Max(rectangle.Y1, rectangle.Y2));
            if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                return;
            var body = (PCB.IPCB_ComponentBody)primitive;
            var z0 = body.GetStandoffHeight();
            var z1 = z0 + body.GetOverallHeight();
            minZ = Math.Min(minZ, Math.Min(z0, z1));
            maxZ = Math.Max(maxZ, Math.Max(z0, z1));
        }
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "Selected-object 3D fit requires a PCB iterator.");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (!selected.Contains(primitive.GetState_UniqueId()))
                    continue;
                Include(primitive);
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    continue;
                var groupIterator = PCB.IPCB_GroupHelper.GroupIterator_Create((PCB.IPCB_Group)primitive);
                if (groupIterator is null)
                    continue;
                try
                {
                    groupIterator.SetState_FilterAll();
                    for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(groupIterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(groupIterator))
                        if (child.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                            Include(child);
                }
                finally { var ownedGroup = groupIterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy((PCB.IPCB_Group)primitive, ref ownedGroup); }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        if (!found)
            throw new ApiException(422, "PCB_SELECTED_FIT_EMPTY", "No selected primitives were available for native 3D fitting.");
        return new(minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static ComponentBounds3D ReadBoardBounds3D(PCB.IPCB_Board board)
    {
        var outline = ReadBoardOutlineBounds(board);
        double minX = outline.MinX;
        double minY = outline.MinY;
        double maxX = outline.MaxX;
        double maxY = outline.MaxY;
        double minZ = 0;
        double maxZ = 0;
        void IncludeBody(PCB.IPCB_ComponentBody body)
        {
            var z0 = body.GetStandoffHeight();
            var z1 = z0 + body.GetOverallHeight();
            minZ = Math.Min(minZ, Math.Min(z0, z1));
            maxZ = Math.Max(maxZ, Math.Max(z0, z1));
        }
        var iterator = PCB.IPCB_BoardHelper.BoardIterator_Create(board) ?? throw new ApiException(422, "PCB_ITERATOR_UNAVAILABLE", "3D board framing requires a PCB iterator.");
        try
        {
            iterator.SetState_FilterAll();
            for (var primitive = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(iterator); primitive is not null; primitive = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(iterator))
            {
                if (primitive.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                {
                    IncludeBody((PCB.IPCB_ComponentBody)primitive);
                    continue;
                }
                // In a PcbDoc, component bodies ordinarily belong to the
                // component group and are not yielded as top-level board
                // primitives. Without walking that group, side-view fitting
                // incorrectly treats a populated board as zero-height.
                if (primitive.Internal_GetState_ObjectID() != (int)AltiumEnum.Value<PCB.TObjectId>("eComponentObject"))
                    continue;
                var component = (PCB.IPCB_Group)primitive;
                var groupIterator = PCB.IPCB_GroupHelper.GroupIterator_Create(component);
                if (groupIterator is null)
                    continue;
                try
                {
                    groupIterator.SetState_FilterAll();
                    for (var child = PCB.IPCB_AbstractIteratorHelper.FirstPCBObject(groupIterator); child is not null; child = PCB.IPCB_AbstractIteratorHelper.NextPCBObject(groupIterator))
                        if (child.Internal_GetState_ObjectID() == (int)AltiumEnum.Value<PCB.TObjectId>("eComponentBodyObject"))
                            IncludeBody((PCB.IPCB_ComponentBody)child);
                }
                finally { var ownedGroup = groupIterator; PCB.IPCB_GroupHelper.GroupIterator_Destroy(component, ref ownedGroup); }
            }
        }
        finally { var owned = iterator; PCB.IPCB_BoardHelper.BoardIterator_Destroy(board, ref owned); }
        return new(minX, minY, minZ, maxX, maxY, maxZ);
    }

    private static ComponentBounds3D ReadBoardOutlineBounds(PCB.IPCB_Board board)
    {
        var outline = PCB.IPCB_BoardHelper.GetState_BoardOutline(board);
        var polygon = outline is null ? null : PCB.IPCB_BoardOutlineHelper.BoardOutline_GeometricPolygon(outline);
        double minX = double.PositiveInfinity;
        double minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity;
        double maxY = double.NegativeInfinity;
        if (polygon is not null)
            for (var contourIndex = 0; contourIndex < polygon.GetState_Count(); contourIndex++)
            {
                var contour = PCB.IPCB_GeometricPolygonHelper.GetState_Contour(polygon, contourIndex);
                if (contour is null)
                    continue;
                for (var pointIndex = 0; pointIndex < contour.GetState_Count(); pointIndex++)
                {
                    var x = contour.GetState_PointX(pointIndex);
                    var y = contour.GetState_PointY(pointIndex);
                    minX = Math.Min(minX, x);
                    minY = Math.Min(minY, y);
                    maxX = Math.Max(maxX, x);
                    maxY = Math.Max(maxY, y);
                }
            }
        if (double.IsInfinity(minX))
        {
            var fallback = PCB.IPCB_BoardHelper.WindowBoundingRectangle(board);
            minX = Math.Min(fallback.X1, fallback.X2);
            minY = Math.Min(fallback.Y1, fallback.Y2);
            maxX = Math.Max(fallback.X1, fallback.X2);
            maxY = Math.Max(fallback.Y1, fallback.Y2);
        }
        return new(minX, minY, 0, maxX, maxY, 0);
    }

    private static void ApplyBoundsFit3D(PCB.IPCB_GraphicalView graphical, CameraOrientation orientation, string view, CameraPose twoDFrame, ComponentBounds3D bounds, double aspectRatio, double initialScale = 1d)
    {
        // Project Altium's own primitive/body AABB through the requested camera.
        // The zoom is never increased beyond the validated 2D frame: a passive
        // therefore keeps exactly the 2D scale unless its 3D projection needs
        // more space, while tall connector bodies are zoomed out just enough.
        static (double X, double Y, double Z) RotateInverse(double x, double y, double z, CameraOrientation q)
        {
            var qx = -q.QuatX;
            var qy = -q.QuatY;
            var qz = -q.QuatZ;
            var qw = q.QuatW;
            var tx = 2 * (qy * z - qz * y);
            var ty = 2 * (qz * x - qx * z);
            var tz = 2 * (qx * y - qy * x);
            return (x + qw * tx + (qy * tz - qz * ty), y + qw * ty + (qz * tx - qx * tz), z + qw * tz + (qx * ty - qy * tx));
        }
        var cx = (bounds.MinX + bounds.MaxX) / 2d;
        var cy = (bounds.MinY + bounds.MaxY) / 2d;
        var cz = (bounds.MinZ + bounds.MaxZ) / 2d;
        var minU = double.PositiveInfinity;
        var minV = double.PositiveInfinity;
        var maxU = double.NegativeInfinity;
        var maxV = double.NegativeInfinity;
        foreach (var x in new[] { bounds.MinX, bounds.MaxX })
            foreach (var y in new[] { bounds.MinY, bounds.MaxY })
                foreach (var z in new[] { bounds.MinZ, bounds.MaxZ })
                {
                    var p = RotateInverse(x - cx, y - cy, z - cz, orientation);
                    minU = Math.Min(minU, p.X);
                    maxU = Math.Max(maxU, p.X);
                    minV = Math.Min(minV, p.Y);
                    maxV = Math.Max(maxV, p.Y);
                }
        var baseWidth = (bounds.MaxX - bounds.MinX) * 1.30;
        var baseHeight = (bounds.MaxY - bounds.MinY) * 1.30;
        var projectedWidth = Math.Max(1, (maxU - minU) * 1.30);
        var projectedHeight = Math.Max(1, (maxV - minV) * 1.30);
        var baseSpan = Math.Max(baseWidth, baseHeight * aspectRatio);
        var projectedSpan = Math.Max(projectedWidth, projectedHeight * aspectRatio);
        var requestedZoom = twoDFrame.Zoom * Math.Min(1d, baseSpan / projectedSpan) * 0.92 * initialScale;
        graphical.SetState_Camera((float)cx, (float)cy, (float)cz, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, requestedZoom);
        graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
        System.Windows.Forms.Application.DoEvents();
        var actual = ReadCameraPose(graphical, view);
        var tolerance = Math.Max(1e-10, Math.Abs(requestedZoom) * 1e-4);
        // Camera look-at coordinates are stored as IEEE-754 singles. At the
        // usual 500,000,000 internal-coordinate origin their ULP is 32 units.
        const double coordinateReadbackTolerance = 64d;
        if (Math.Abs(actual.LookX - cx) > coordinateReadbackTolerance || Math.Abs(actual.LookY - cy) > coordinateReadbackTolerance || Math.Abs(actual.LookZ - cz) > coordinateReadbackTolerance || Math.Abs(actual.Zoom - requestedZoom) > tolerance)
            throw new ApiException(422, "PCB_3D_BOUNDS_FRAME_READBACK_FAILED", view, new
            {
                bounds,
                projected_width = projectedWidth,
                projected_height = projectedHeight,
                requested_zoom = requestedZoom,
                actual
            });
    }

    private sealed record PixelBounds(int Left, int Top, int Right, int Bottom, int Count)
    {
        public int Width => Right - Left + 1; public int Height => Bottom - Top + 1;
    }

    // Scans the pixel copy the frame already holds (no second 6.4 MB copy out of the bitmap).
    private static PixelBounds FindRenderedObjectBounds(PcbFrame frame) =>
        TryFindRenderedObjectBounds(frame) ?? throw new ApiException(422, "PCB_RENDER_OBJECT_NOT_FOUND", "The native 3D frame did not contain enough foreground pixels to fit the component.", new
        {
            frame.Bitmap.Width,
            frame.Bitmap.Height
        });

    private static PixelBounds? TryFindRenderedObjectBounds(PcbFrame frame)
    {
        var found = RenderedObjectBounds.Find(frame.Pixels.AsSpan(0, frame.Stride * frame.Bitmap.Height), frame.Bitmap.Width, frame.Bitmap.Height, frame.Stride);
        return found is { } bounds ? new(bounds.Left, bounds.Top, bounds.Right, bounds.Bottom, bounds.Count) : null;
    }

    private static bool InsideFitMargins(PixelBounds? bounds, int width, int height) =>
        FitMargins.AcceptOptimistic(bounds is null ? null : (bounds.Left, bounds.Top, bounds.Right, bounds.Bottom), width, height);

    // One frame at the current camera, guarded against a stale frame (identical to the last frame rendered before
    // the camera change: re-rendered for up to 120 ms, as the fit loop does), with its foreground bounds when the
    // foreground stays inside the fit margins. Null hash: the frame is not good enough; the caller falls back.
    private static string? RenderMarginVerifiedFrame(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height) =>
        RenderMarginVerifiedFrame(graphical, destinationRect, sourceRect, width, height, out _);

    private static string? RenderMarginVerifiedFrame(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height, out PixelBounds? foreground)
    {
        using var profSpan = Prof.Span("render.margin_check");
        var before = lastPcbFrameHash;
        JobPhases.Count("fit.frames");
        var frame = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
        var staleUntil = Environment.TickCount64 + 120;
        while (before is not null && frame.PixelHash == before && Environment.TickCount64 < staleUntil)
        {
            JobPhases.Count("fit.stale_frames");
            frame.Dispose();
            Pump(20);
            frame = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
        }
        using var owned = frame;
        foreground = TryFindRenderedObjectBounds(frame);
        return InsideFitMargins(foreground, width, height) ? frame.PixelHash : null;
    }

    private static (double X, double Y, double Z) RotateForward(double x, double y, double z, CameraOrientation q)
    {
        var tx = 2 * (q.QuatY * z - q.QuatZ * y);
        var ty = 2 * (q.QuatZ * x - q.QuatX * z);
        var tz = 2 * (q.QuatX * y - q.QuatY * x);
        return (x + q.QuatW * tx + (q.QuatY * tz - q.QuatZ * ty), y + q.QuatW * ty + (q.QuatZ * tx - q.QuatX * tz), z + q.QuatW * tz + (q.QuatX * ty - q.QuatY * tx));
    }

    // Returns the equality hash of the last fit frame when the camera was left untouched after it (the capture may
    // count it as its first frame), otherwise null.
    private static string? PrepareVerifiedPixelFit2D(PCB.IPCB_GraphicalView graphical, GraphicalInterface.IPCBGraphicalViewInterface native, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height)
    {
        using var profSpan = Prof.Span("render.fit2d");
        // Optimistic one-frame fit: the direct fit (component plus 3D body bounds, 15 % padding) usually frames the
        // footprint well already. Accept that frame when its foreground pixels stay inside the fit margins.
        var accepted = RenderMarginVerifiedFrame(graphical, destinationRect, sourceRect, width, height, out var foreground);
        if (accepted is not null && foreground is not null)
        {
            if (!FitMargins.Underfilled((foreground.Left, foreground.Top, foreground.Right, foreground.Bottom), width, height))
            {
                JobPhases.Count("fit.optimistic");
                return accepted;
            }
            // Underfilled (bounds much larger than the visible pixels, typical for tiny footprints): the whole
            // footprint is inside the margins already, so refit from these pixels without the back-off.
            JobPhases.Count("fit.underfill");
            return ApplyVerifiedPixelFit(graphical, native, CanonicalOrientation("top"), "2d", destinationRect, sourceRect, width, height);
        }
        // Fallback: back off and refit from the pixels, as before.
        JobPhases.Count("fit.fallback");
        var pose = ReadCameraPose(graphical, "2d");
        graphical.SetState_Camera(pose.LookX, pose.LookY, pose.LookZ, pose.QuatX, pose.QuatY, pose.QuatZ, pose.QuatW, pose.Zoom * 0.50);
        graphical.SetState_CameraUpVector(pose.UpX, pose.UpY, pose.UpZ);
        System.Windows.Forms.Application.DoEvents();
        return ApplyVerifiedPixelFit(graphical, native, CanonicalOrientation("top"), "2d", destinationRect, sourceRect, width, height);
    }

    private static string? ApplyVerifiedPixelFit(PCB.IPCB_GraphicalView graphical, GraphicalInterface.IPCBGraphicalViewInterface native, CameraOrientation orientation, string view, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height, ComponentBounds3D? geometryBounds = null)
    {
        // Altium's component/body rectangles do not include every transformed
        // STEP vertex.  Fit against native RenderToDC pixels, while retaining
        // native camera state as the sole source of geometry and projection.
        var right = RotateForward(1, 0, 0, orientation);
        var up = RotateForward(0, 1, 0, orientation);
        PixelBounds? last = null;
        string? previousFrame = null;
        for (var attempt = 0; attempt < 5; attempt++)
        {
            JobPhases.Count("fit.iterations");
            var bounds = WaitForRenderedObjectBounds(graphical, destinationRect, sourceRect, width, height, view, previousFrame, out var frameHash);
            previousFrame = frameHash;
            last = bounds;
            var marginX = Math.Max(24, width / 20);
            var marginY = Math.Max(24, height / 20);
            if (bounds.Left >= marginX && bounds.Right < width - marginX && bounds.Top >= marginY && bounds.Bottom < height - marginY && attempt > 0)
                return frameHash;   // the camera is untouched since this frame
            var pose = ReadCameraPose(graphical, view);
            var delta = 1000000;
            native.PCBLocationToClient((int)Math.Round(pose.LookX), (int)Math.Round(pose.LookY), out var originX, out var originY);
            native.PCBLocationToClient((int)Math.Round(pose.LookX) + delta, (int)Math.Round(pose.LookY), out var xX, out var xY);
            native.PCBLocationToClient((int)Math.Round(pose.LookX), (int)Math.Round(pose.LookY) + delta, out var yX, out var yY);
            var scales = new List<double>();
            var xProjection = Math.Sqrt(right.X * right.X + up.X * up.X);
            var yProjection = Math.Sqrt(right.Y * right.Y + up.Y * up.Y);
            if (xProjection > 1e-4)
                scales.Add(Math.Sqrt((xX - originX) * (double)(xX - originX) + (xY - originY) * (double)(xY - originY)) / delta / xProjection);
            if (yProjection > 1e-4)
                scales.Add(Math.Sqrt((yX - originX) * (double)(yX - originX) + (yY - originY) * (double)(yY - originY)) / delta / yProjection);
            var pixelsPerUnit = scales.Where(value => value > 1e-12).DefaultIfEmpty(0).Average();
            if (pixelsPerUnit <= 0 && geometryBounds is not null)
            {
                // AD26's PCBLocationToClient projects only PCB XY. In a true
                // side-on orthographic camera both XY probes can collapse to
                // one client pixel even though RenderToDC is valid. Derive the
                // scale from two independent Altium-native facts instead: the
                // typed 3D object bounds and the observed native pixel bounds.
                var projected = ProjectedSpan(geometryBounds, orientation);
                var fallback = new List<double>();
                if (projected.Width > 1e-9)
                    fallback.Add(bounds.Width / projected.Width);
                if (projected.Height > 1e-9)
                    fallback.Add(bounds.Height / projected.Height);
                pixelsPerUnit = fallback.Where(value => value > 1e-12).DefaultIfEmpty(0).Average();
            }
            if (pixelsPerUnit <= 0)
                throw new ApiException(422, "PCB_RENDER_SCALE_UNAVAILABLE", "Altium did not expose a usable world-to-client scale for 3D fitting.", new
                {
                    view,
                    originX,
                    originY,
                    xX,
                    xY,
                    yX,
                    yY
                });
            var offsetX = (bounds.Left + bounds.Right) / 2d - (width - 1) / 2d;
            var offsetY = (bounds.Top + bounds.Bottom) / 2d - (height - 1) / 2d;
            var lookX = pose.LookX + right.X * offsetX / pixelsPerUnit - up.X * offsetY / pixelsPerUnit;
            var lookY = pose.LookY + right.Y * offsetX / pixelsPerUnit - up.Y * offsetY / pixelsPerUnit;
            var lookZ = pose.LookZ + right.Z * offsetX / pixelsPerUnit - up.Z * offsetY / pixelsPerUnit;
            var targetWidth = width - 2d * marginX;
            var targetHeight = height - 2d * marginY;
            var zoomScale = Math.Min(targetWidth / Math.Max(1, bounds.Width), targetHeight / Math.Max(1, bounds.Height));
            var zoom = pose.Zoom * Math.Min(6d, Math.Max(0.15, zoomScale)) * 0.96;
            graphical.SetState_Camera((float)lookX, (float)lookY, (float)lookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, zoom);
            graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
            // No fixed 120 ms pump: the next frame is re-rendered only if it still equals this one.
            System.Windows.Forms.Application.DoEvents();
        }
        last = WaitForRenderedObjectBounds(graphical, destinationRect, sourceRect, width, height, view);
        var requiredX = Math.Max(16, width / 40);
        var requiredY = Math.Max(16, height / 40);
        if (last.Left < requiredX || last.Right >= width - requiredX || last.Top < requiredY || last.Bottom >= height - requiredY)
        {
            var pose = ReadCameraPose(graphical, view);
            var safeScale = Math.Min((width - 2d * requiredX) / Math.Max(1, last.Width), (height - 2d * requiredY) / Math.Max(1, last.Height)) * 0.90;
            graphical.SetState_Camera(pose.LookX, pose.LookY, pose.LookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, pose.Zoom * Math.Min(0.95, safeScale));
            graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
            Pump(250);
            last = WaitForRenderedObjectBounds(graphical, destinationRect, sourceRect, width, height, view);
        }
        if (last.Left < requiredX || last.Right >= width - requiredX || last.Top < requiredY || last.Bottom >= height - requiredY)
        {
            // Some native 3D views publish the camera field before their draw
            // cache has consumed it. A final conservative zoom-out with a
            // longer event-pump window makes the safety state observable; it
            // never zooms in and therefore cannot crop previously visible
            // geometry.
            var pose = ReadCameraPose(graphical, view);
            graphical.SetState_Camera(pose.LookX, pose.LookY, pose.LookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, pose.Zoom * 0.70);
            graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
            Pump(350);
            last = WaitForRenderedObjectBounds(graphical, destinationRect, sourceRect, width, height, view);
        }
        if (last.Left < requiredX || last.Right >= width - requiredX || last.Top < requiredY || last.Bottom >= height - requiredY)
            throw new ApiException(422, "PCB_RENDER_FRAMING_FAILED", "Native pixel fitting did not leave the required safety margin.", new
            {
                view,
                bounds = last,
                required_margin_px = new
                {
                    x = requiredX,
                    y = requiredY
                },
                size = new
                {
                    width,
                    height
                }
            });
        return null;
    }

    private static PixelBounds WaitForRenderedObjectBounds(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height, string view)
        => WaitForRenderedObjectBounds(graphical, destinationRect, sourceRect, width, height, view, null, out _);

    // previousFrame: pixel hash of the frame before the last camera change. A frame identical to it
    // may predate the change, so it is re-rendered (briefly pumping messages, at most the 120 ms the
    // fit used to wait unconditionally) before its bounds are used.
    private static PixelBounds WaitForRenderedObjectBounds(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height, string view, string? previousFrame, out string frameHash)
    {
        // A newly selected 3D orientation can expose its camera state before
        // AD26 has rebuilt the RenderToDC display list. Treat only the exact
        // empty-foreground condition as transient; every other framing error
        // remains immediate and fail-closed.
        ApiException? last = null;
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            JobPhases.Count("fit.frames");
            JobPhases.Mark("fit.before_frame");
            var frame = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
            var staleUntil = Environment.TickCount64 + 120;
            while (previousFrame is not null && frame.PixelHash == previousFrame && Environment.TickCount64 < staleUntil)
            {
                JobPhases.Count("fit.stale_frames");
                frame.Dispose();
                Pump(20);
                frame = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
            }
            using var owned = frame;
            frameHash = frame.PixelHash;
            JobPhases.Mark("fit.frame");
            try
            {
                PixelBounds found;
                using (Prof.Span("render.fit_scan"))
                    found = FindRenderedObjectBounds(frame);
                JobPhases.Mark("fit.scan");
                return found;
            }
            catch (ApiException error) when (error.Code == "PCB_RENDER_OBJECT_NOT_FOUND")
            {
                last = error;
                if (attempt < 6)
                    Pump(100 * attempt);
            }
        }
        throw new ApiException(422, "PCB_RENDER_OBJECT_NOT_FOUND", "The native 3D display list remained empty after bounded in-process retries.", new
        {
            view,
            width,
            height,
            attempts = 6,
            camera = ReadCameraPose(graphical, view),
            last_details = last?.Details
        });
    }

    private static (double Width, double Height) ProjectedSpan(ComponentBounds3D bounds, CameraOrientation orientation)
    {
        static (double X, double Y, double Z) Inverse(double x, double y, double z, CameraOrientation q)
        {
            var qx = -q.QuatX;
            var qy = -q.QuatY;
            var qz = -q.QuatZ;
            var qw = q.QuatW;
            var tx = 2 * (qy * z - qz * y);
            var ty = 2 * (qz * x - qx * z);
            var tz = 2 * (qx * y - qy * x);
            return (x + qw * tx + (qy * tz - qz * ty), y + qw * ty + (qz * tx - qx * tz), z + qw * tz + (qx * ty - qy * tx));
        }
        var cx = (bounds.MinX + bounds.MaxX) / 2d;
        var cy = (bounds.MinY + bounds.MaxY) / 2d;
        var cz = (bounds.MinZ + bounds.MaxZ) / 2d;
        var minX = double.PositiveInfinity;
        var minY = double.PositiveInfinity;
        var maxX = double.NegativeInfinity;
        var maxY = double.NegativeInfinity;
        foreach (var x in new[] { bounds.MinX, bounds.MaxX })
            foreach (var y in new[] { bounds.MinY, bounds.MaxY })
                foreach (var z in new[] { bounds.MinZ, bounds.MaxZ })
                {
                    var point = Inverse(x - cx, y - cy, z - cz, orientation);
                    minX = Math.Min(minX, point.X);
                    maxX = Math.Max(maxX, point.X);
                    minY = Math.Min(minY, point.Y);
                    maxY = Math.Max(maxY, point.Y);
                }
        return (Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private static void EnsurePcb3D(PCB.IPCB_GraphicalView graphical, GraphicalInterface.IPCBGraphicalViewInterface nativeCamera)
    {
        if (graphical.Is3D())
            return;
        AutomationModule.ReportActivity("render.3d.initialize", "Initializing Altium's native 3D canvas with animation duration forced to zero", null, null, new
        {
            animation_duration_ms = 0,
            restart_safe = false
        });
        var timer = Stopwatch.StartNew();
        foreach (var state in new[] { 0, 1 })
        {
            nativeCamera.PrepareTo3D(state);
            graphical.SetIs3D(true);
            System.Windows.Forms.Application.DoEvents();
            if (graphical.Is3D())
                break;
        }
        if (!graphical.Is3D())
        {
            var api = DXP.GlobalVars.ClientApi ?? throw new ApiException(503, "CLIENT_API_UNAVAILABLE", "Altium's client API is unavailable for zero-duration 3D initialization.");
            var previousSpeed = api.GetPrefAnimationSpeed();
            try
            {
                api.SetPrefAnimationSpeed(0);
                var client = DXP.GlobalVars.Client ?? throw new ApiException(503, "CLIENT_UNAVAILABLE", "Altium's client is unavailable for native 3D initialization.");
                RunProcess(client, "PCB:SwitchTo3D", "");
                for (var attempt = 0; attempt < 200 && !graphical.Is3D(); attempt++)
                {
                    System.Windows.Forms.Application.DoEvents();
                    Thread.Sleep(5);
                }
            }
            finally { api.SetPrefAnimationSpeed(previousSpeed); }
        }
        timer.Stop();
        if (!graphical.Is3D())
            throw new ApiException(422, "PCB_DIRECT_3D_FAILED", "Altium rejected the zero-duration native 3D initialization.", new
            {
                elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3)
            });
        AutomationModule.ReportActivity("render.3d.initialize", "Altium native 3D canvas is ready", null, null, new
        {
            animation_duration_ms = 0,
            elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3),
            restart_safe = true
        });
    }

    private static void ApplyNativeExtents(PCB.IPCB_GraphicalView graphical, CameraOrientation? orientation, string view)
    {
        var current = ReadCameraPose(graphical, view);
        if (orientation is not null)
        {
            graphical.SetState_Camera(current.LookX, current.LookY, current.LookZ, orientation.QuatX, orientation.QuatY, orientation.QuatZ, orientation.QuatW, current.Zoom);
            graphical.SetState_CameraUpVector(orientation.UpX, orientation.UpY, orientation.UpZ);
        }
        if (!graphical.GetExtents_CameraIncludeComponents(out var lookX, out var lookY, out var lookZ, out var zoom, out var extentWidth, out var extentHeight, false))
            throw new ApiException(422, "PCB_CAMERA_EXTENTS_FAILED", view);
        var pose = orientation ?? new CameraOrientation(current.QuatX, current.QuatY, current.QuatZ, current.QuatW, current.UpX, current.UpY, current.UpZ);
        var requestedZoom = orientation is null ? zoom : zoom * 0.65;
        graphical.SetState_Camera(lookX, lookY, lookZ, pose.QuatX, pose.QuatY, pose.QuatZ, pose.QuatW, requestedZoom);
        graphical.SetState_CameraUpVector(pose.UpX, pose.UpY, pose.UpZ);
        System.Windows.Forms.Application.DoEvents();
        var actual = ReadCameraPose(graphical, view);
        var zoomTolerance = Math.Max(1e-10, Math.Abs(requestedZoom) * 1e-4);
        if (Math.Abs(actual.LookX - lookX) > 1f || Math.Abs(actual.LookY - lookY) > 1f || Math.Abs(actual.LookZ - lookZ) > 1f || Math.Abs(actual.Zoom - requestedZoom) > zoomTolerance)
            throw new ApiException(422, "PCB_DIRECT_FIT_READBACK_FAILED", view, new
            {
                extent_width = extentWidth,
                extent_height = extentHeight,
                requested = new
                {
                    lookX,
                    lookY,
                    lookZ,
                    zoom = requestedZoom
                },
                zoom_tolerance = zoomTolerance,
                actual
            });
    }

    private static CameraPose ReadCameraPose(PCB.IPCB_GraphicalView graphical, string view)
    {
        if (!graphical.GetState_Camera(out var lookX, out var lookY, out var lookZ, out var quatX, out var quatY, out var quatZ, out var quatW, out var zoom))
            throw new ApiException(422, "PCB_CAMERA_READBACK_FAILED", view);
        var hasUp = graphical.GetState_CameraUpVector(out var upX, out var upY, out var upZ);
        return new(lookX, lookY, lookZ, quatX, quatY, quatZ, quatW, zoom, upX, upY, upZ, hasUp);
    }

    private static object RenderSchLib(IClient client, string path, string output, JsonElement parameters, int width, int height, bool force)
    {
        using var profSpan = Prof.Span("render.schlib");
        var formats = Strings(parameters, "formats");
        if (formats.Length == 0)
            formats = ["png"];
        formats = formats.Select(value => value.Trim().ToLowerInvariant()).ToArray();
        RequireUnique(formats, "formats");
        var unsupported = formats.Where(value => value is not ("png" or "emf")).ToArray();
        if (unsupported.Length > 0)
            throw new ApiException(400, "UNSUPPORTED_RENDER_FORMAT", "The native extension supports png and emf. Request svg through the portable controller, which converts the native EMF while preserving text.", new
            {
                unsupported
            });
        var wantsVector = formats.Contains("emf");
        var entries = parameters.TryGetProperty("symbols", out var symbols) ? symbols.ValueKind == JsonValueKind.Array ? symbols.EnumerateArray().ToArray() : throw new ApiException(400, "INVALID_FIELD_TYPE", "symbols must be an array.") : [];
        if (entries.Length == 0)
            throw new ApiException(400, "SYMBOLS_REQUIRED", "SchLib rendering requires symbols: [{name, parts?}] (parts defaults to every part of the symbol).");
        foreach (var entry in entries)
            JsonFields.Only(entry, "render.library symbol", "name", "parts");
        RequireUnique(entries.Select(entry => RequiredString(entry, "name")).ToArray(), "symbols.name");
        // An entry without "parts" renders every part of the symbol (its native part count), not only part 1.
        var requested = entries.Select(entry => entry.TryGetProperty("parts", out var given) && given.ValueKind != JsonValueKind.Null
            ? IntValue(entry, "parts", 1, 1, 256) : (int?)null).ToArray();
        if (requested.Sum(value => value ?? 1) > MaxCaptures)
            throw new ApiException(400, "TOO_MANY_CAPTURES", $"Maximum is {MaxCaptures}.");
        var document = IClientHelper.GetDocumentByPath(client, path) ?? IClientHelper.OpenDocument(client, "SCHLIB", path)
            ?? throw new ApiException(422, "SCHLIB_OPEN_FAILED", path);
        var server = SCH.GlobalVars.SchServer ?? throw new ApiException(503, "SCH_SERVER_UNAVAILABLE", "SCH server is unavailable after opening SchLib.");
        var library = SCH.ISch_ServerInterfaceHelper.GetSchDocumentByPath(server, path) as SCH.ISch_Lib
            ?? throw new ApiException(422, "SCHLIB_NATIVE_UNAVAILABLE", "The opened SchLib is unavailable through the schematic server.");
        var partCounts = entries.Select((entry, index) => requested[index] ?? Math.Clamp(
            (SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, RequiredString(entry, "name"))
                ?? throw new ApiException(404, "SYMBOL_NOT_FOUND", RequiredString(entry, "name"))).GetState_PartCountNoPart0(), 1, 256)).ToArray();
        var count = partCounts.Sum();
        if (count > MaxCaptures)
            throw new ApiException(400, "TOO_MANY_CAPTURES", $"Maximum is {MaxCaptures}.");
        var sourceHash = HashFile(path);
        _componentHashes = LibraryStateActions.CachedComponentHashes(path, sourceHash);
        var captures = new List<object>();
        var vectors = new List<object>();
        var timer = Stopwatch.StartNew();
        var completedCaptures = 0;
        AutomationModule.ReportActivity("render.batch", "Starting native SchLib render batch", 0, count, new
        {
            symbol_count = entries.Length,
            part_count = count,
            path,
            restart_safe = false
        });
        for (var entryIndex = 0; entryIndex < entries.Length; entryIndex++)
        {
            var entry = entries[entryIndex];
            var name = RequiredString(entry, "name");
            var parts = partCounts[entryIndex];
            SCH.ISch_Component? component = null;
            for (var part = 1; part <= parts; part++)
            {
                if (!force && TryCachedCapture(sourceHash, output, name, part, "2d", null, width, height, out var cached))
                {
                    captures.Add(cached);
                    AutomationModule.ReportActivity("render.cache", $"Reused {name} part {part}/{parts} ({completedCaptures + 1}/{count})", completedCaptures, count, new
                    {
                        symbol = name,
                        part,
                        parts,
                        cache = "hit",
                        restart_safe = true
                    });
                }
                else
                {
                    AutomationModule.ReportActivity("render.capture", $"Rendering {name} part {part}/{parts} ({completedCaptures + 1}/{count})", completedCaptures, count, new
                    {
                        symbol = name,
                        part,
                        parts,
                        restart_safe = false
                    });
                    component ??= SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, name) ?? throw new ApiException(404, "SYMBOL_NOT_FOUND", name);
                    SCH.ISch_LibHelper.SetState_Current_SchComponent(library, component);
                    captures.Add(CaptureStableSchComponent(server, component, path, sourceHash, output, name, part, width, height));
                }
                if (wantsVector)
                    vectors.Add(RenderSchComponentVector(server, component ??= SCH.ISch_LibHelper.GetState_SchComponentByLibRef(library, name) ?? throw new ApiException(404, "SYMBOL_NOT_FOUND", name), path, output, name, part));
                completedCaptures++;
                AutomationModule.ReportActivity("render.capture", $"Rendered {name} part {part}/{parts} ({completedCaptures}/{count})", completedCaptures, count, new
                {
                    symbol = name,
                    part,
                    parts,
                    restart_safe = false
                });
            }
        }
        timer.Stop();
        AutomationModule.ReportActivity("render.complete", "Native SchLib render batch complete", completedCaptures, count, new
        {
            symbol_count = entries.Length,
            restart_safe = true
        });
        return new
        {
            status = "succeeded",
            kind = "SchLib",
            path,
            source_sha256 = sourceHash,
            capture_count = captures.Count,
            vector_count = vectors.Count,
            formats,
            elapsed_ms = Math.Round(timer.Elapsed.TotalMilliseconds, 3),
            captures,
            vectors,
            capture_backend = "ISch_ServerInterface.PaintLoadedComponentThumbnail",
            vector_backend = wantsVector ? "IComponentMetafilePainter.DrawToMetafile" : null,
            authority = "typed ISch_Lib part selection + Altium native component thumbnail/metafile painters"
        };
    }

    private static object RenderSchComponentVector(SCH.ISch_ServerInterface server, SCH.ISch_Component component, string libraryPath, string output, string name, int part)
    {
        using var profSpan = Prof.Span("render.sch_component_vector");
        var slug = Slug(name) + $"--part-{part}--2d";
        var emfPath = Path.Combine(output, slug + ".emf");
        var painter = SCH.ISch_ServerInterfaceHelper.CreateComponentMetafilePainter(server) ?? throw new ApiException(422, "SCH_METAFILE_PAINTER_UNAVAILABLE", name);
        painter.SetComponent(name, libraryPath);
        var parameterText = new HashSet<string>(StringComparer.Ordinal);
        var protectedText = new List<string>();
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
        var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text();
        if (!string.IsNullOrEmpty(designator))
            protectedText.Add(designator);
        if (iterator is not null)
            try
            {
                for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
                {
                    var objectId = value.Internal_GetState_ObjectId();
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eParameter"))
                    {
                        var text = value.GetState_Text();
                        if (string.IsNullOrEmpty(text))
                            continue;
                        parameterText.Add(text);
                        var parameter = (SCH.ISch_Parameter)value;
                        if (parameter.GetState_Name().Equals("Comment", StringComparison.OrdinalIgnoreCase) && !((SCH.ISch_ComplexText)value).GetState_IsHidden())
                            protectedText.Add(text);
                    }
                    else if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                    {
                        var pin = (SCH.ISch_Pin)value;
                        var graphical = (SCH.ISch_GraphicalObject)value;
                        var owner = graphical.GetState_OwnerPartId();
                        if (owner != 0 && owner != part)
                            continue;
                        // The metafile painter can emit pin text even when the low-level show flags are
                        // false (notably inverted/output names). Protect every native pin identity so
                        // component-parameter de-duplication can never erase electrical pin labels.
                        if (!string.IsNullOrEmpty(pin.GetState_Name()))
                        {
                            protectedText.Add(pin.GetState_Name());
                            var renderedName = pin.GetState_Name().Replace("\\", "");
                            if (renderedName.Length > 0 && !renderedName.Equals(pin.GetState_Name(), StringComparison.Ordinal))
                                protectedText.Add(renderedName);
                        }
                        if (!string.IsNullOrEmpty(pin.GetState_Designator()))
                            protectedText.Add(pin.GetState_Designator());
                    }
                }
            }
            finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
        try
        {
            painter.GetType().InvokeMember("DrawToMetafile", BindingFlags.InvokeMethod, null, painter, new object[] { part, 0, 0, emfPath });
        }
        catch (Exception error) { throw new ApiException(422, "SCH_NATIVE_METAFILE_RENDER_FAILED", error.Message, new { name, part, error = error.ToString() }); }
        if (!File.Exists(emfPath) || new FileInfo(emfPath).Length < 88)
            throw new ApiException(422, "SCH_NATIVE_METAFILE_EMPTY", emfPath, new
            {
                name,
                part
            });
        return new
        {
            name,
            part,
            parameter_text = parameterText.OrderBy(value => value, StringComparer.Ordinal).ToArray(),
            protected_text = protectedText.ToArray(),
            native = new
            {
                format = "emf",
                path = emfPath,
                sha256 = HashFile(emfPath),
                bytes = new FileInfo(emfPath).Length,
                backend = "IComponentMetafilePainter.DrawToMetafile"
            }
        };
    }

    private static object? SetPcbView(IClient client, PCB.IPCB_Board board, string requested, int targetWidth = 0, int targetHeight = 0)
    {
        using var profSpan = Prof.Span("render.set_view");
        var view = CanonicalView(requested);
        var graphical = PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view.");
        if (targetWidth > 0 && targetHeight > 0)
        {
            EnsurePcb2D(client, board);
            ApplyDirectFit2D(board, null, targetWidth, targetHeight);
            var twoDFrame = ReadCameraPose(graphical, "2d");
            if (view == "2d")
                return null;
            DXP.IRect frameRect = new DXP.Rect { Left = 0, Top = 0, Right = targetWidth, Bottom = targetHeight };
            // The 0.22 seed used for isolated footprint models can reduce a
            // long, shallow full board to sub-pixel height in side views,
            // leaving pixel verification with no foreground from which to
            // recover. Board bounds are already authoritative, so begin near
            // their calculated fit and let the native pixel gate zoom out.
            ApplyDirectCamera(board, CanonicalOrientation(view), view, twoDFrame, ReadBoardBounds3D(board), targetWidth / (double)targetHeight, frameRect, frameRect, targetWidth, targetHeight, true, 0.85);
            return CameraState(graphical, view, false, view == "top" ? 0 : 0.10, view == "top" ? "exact-native-2d-frame" : "native-render-verified-3d-fit");
        }
        if (view == "2d")
        {
            EnsurePcb2D(client, board);
            ApplyDirectFit2D(board);
            return null;
        }
        GraphicalInterface.IPCBGraphicalViewInterface native;
        try
        {
            native = (GraphicalInterface.IPCBGraphicalViewInterface)(object)graphical;
        }
        catch (Exception error) { throw new ApiException(422, "PCB_NATIVE_CAMERA_UNAVAILABLE", graphical.GetType().FullName ?? graphical.GetType().Name, new { error = error.Message }); }
        EnsurePcb3D(graphical, native);
        ApplyPcbRenderProfile(board, native, true);
        var orientation = CanonicalOrientation(view);
        ApplyProjection(native, view);
        ApplyNativeExtents(graphical, orientation, view);
        return CameraState(graphical, view, false);
    }

    private static object CameraState(PCB.IPCB_GraphicalView view, string requested, bool isPerspective, double framingMargin = 0, string framingMode = "altium-native-extents")
    {
        if (!view.GetState_Camera(out var lookX, out var lookY, out var lookZ, out var quatX, out var quatY, out var quatZ, out var quatW, out var zoom))
            throw new ApiException(422, "PCB_CAMERA_READBACK_FAILED", requested);
        var hasUp = view.GetState_CameraUpVector(out var upX, out var upY, out var upZ);
        // The projection Altium actually drew with (readback), not the requested one.
        try { isPerspective = view.Is3D() && (((GraphicalInterface.IPCBGraphicalViewInterface)(object)view).GetState_ViewConfiguration()?.GetState_IsPerspective() ?? isPerspective); }
        catch (Exception error) when (error is InvalidCastException or COMException) { }
        return new
        {
            requested_view = requested,
            is_3d = view.Is3D(),
            projection = isPerspective ? "perspective" : "orthographic",
            is_perspective = isPerspective,
            camera_fov_deg = isPerspective && view.GetState_CameraFov(out var fov) ? Math.Round(fov, 3) : (double?)null,
            altium_colors = AltiumViewColors(view),
            look_at = new[] { lookX, lookY, lookZ },
            quaternion = new[] { quatX, quatY, quatZ, quatW },
            zoom,
            up_vector = hasUp ? new[] { upX, upY, upZ } : null,
            framing = new
            {
                mode = framingMode,
                zoom_out_fraction = framingMargin,
                readback_validated = true
            }
        };
    }

    private static readonly PCB.TV6_Layer[] IsolationLayers = [AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"),
        AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopOverlay"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomOverlay"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopPaste"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomPaste"),
        AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopSolder"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomSolder"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical9"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical11"),
        AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical13"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical15"),AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16")];
    private static string CanonicalLayer(string layer) => RenderLayerResolver.FixedName(layer) ?? throw new ApiException(400, "UNKNOWN_LAYER", layer);
    private static string LayerToken(string canonical) => canonical.Replace("-", "").Replace(" ", "");
    private static PCB.TV6_Layer V6Layer(string canonical) => LayerToken(canonical).ToLowerInvariant() switch
    {
        "toplayer" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer"),
        "bottomlayer" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"),
        "multilayer" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_MultiLayer"),
        "topoverlay" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopOverlay"),
        "bottomoverlay" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomOverlay"),
        "toppaste" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopPaste"),
        "bottompaste" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomPaste"),
        "topsolder" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopSolder"),
        "bottomsolder" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomSolder"),
        "mechanical9" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical9"),
        "mechanical11" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical11"),
        "mechanical13" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical13"),
        "mechanical15" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical15"),
        "mechanical16" => AltiumEnum.Value<PCB.TV6_Layer>("eV6_Mechanical16"),
        _ => throw new ApiException(400, "UNKNOWN_LAYER", canonical)
    };

    // Library renders key each capture on the component's own content hash (from the observed-state
    // cache) when known, so editing one footprint re-renders only that footprint; otherwise the
    // whole library file hash. Set by RenderPcbLib/RenderSchLib and cleared when RenderLibrary
    // returns, so document and sheet captures (and later jobs) always key on their own file hash.
    private static Dictionary<string, string>? _componentHashes;

    private static string ComponentKey(string sourceHash, string name)
        => _componentHashes is not null && _componentHashes.TryGetValue(name, out var hash) ? "component:" + hash : sourceHash;

    private static string CaptureCacheKey(string sourceHash, string name, int part, string view, string? layer, int width, int height)
        => HashText(string.Join("|", ComponentKey(sourceHash, name), name, part, RendererFingerprint(view, layer, width, height)));

    // Colours are Altium's current view configuration (not etch's); a changed Altium colour scheme needs --force.
    private static string RendererPreferenceProfile(string view, string? layer) => string.Join("|",
        "colors:altium-view-configuration", view == "2d" ? "grid:disabled" : "grid:not-rendered",
        "special-strings:off", "origin-marker:off", "pad-nets:off", "pad-numbers:off", "via-nets:off", "via-span:off",
        "rooms-3d:off", "projection:" + Style.Projection + (Style.Perspective ? "|" + Style.CameraKey : ""), "drc-markers:" + (Style.DrcMarkers ? "on" : "as-document"),
        layer is null ? "layer-mode:full" : "layer-mode:single-exact");

    // Altium's build identity but no etch worker identity: an etch rebuild must not invalidate
    // every capture. Bump RenderCacheVersion when an etch change can alter rendered output.
    private static string RendererFingerprint(string view, string? layer, int width, int height) => string.Join("|",
        RenderCacheVersion, NativeBuildIdentity.Value, view, layer, width, height, RendererPreferenceProfile(view, layer));

    private static ResourceBinding? ReadResourceBinding(JsonElement parameters, string[] selected)
    {
        var type = JsonFields.String(parameters, "resource_type");
        var id = JsonFields.String(parameters, "resource_id");
        var sha = JsonFields.String(parameters, "resource_sha256");
        if (type is null && id is null && sha is null)
            return null;
        if (type is null || id is null || sha is null)
            throw new ApiException(400, "RESOURCE_BINDING_INCOMPLETE", "resource_type, resource_id and resource_sha256 must be supplied together.");
        type = type.ToLowerInvariant();
        if (type is not ("component" or "room" or "board-region"))
            throw new ApiException(400, "RESOURCE_TYPE_UNSUPPORTED", "Fine-grained capture supports component, room and board-region resources.");
        if (selected.Length == 0)
            throw new ApiException(400, "RESOURCE_SELECTION_REQUIRED", "A fine-grained resource capture requires selected_unique_ids.");
        if (!Regex.IsMatch(sha, "^sha256:[0-9a-f]{64}$", RegexOptions.CultureInvariant))
            throw new ApiException(400, "RESOURCE_HASH_INVALID", "resource_sha256 must be qualified lowercase SHA-256.");
        return new ResourceBinding(type, id, sha, selected.Order(StringComparer.Ordinal).ToArray());
    }

    private static string ResourceRenderer(string view, string? layer, int width, int height)
        => RendererFingerprint(view, layer, width, height) + "|native-exact-bound";

    private static string ResourceCacheKey(string documentPath, ResourceBinding binding, string view, string? layer, int width, int height)
        => HashText(JsonSerializer.Serialize(new
        {
            document = HashText(Path.GetFullPath(documentPath).ToUpperInvariant()),
            resource = new
            {
                type = binding.Type,
                id = binding.Id,
                sha256 = binding.Sha256,
                selected_unique_ids = binding.SelectedUniqueIds
            },
            view,
            layer,
            renderer = ResourceRenderer(view, layer, width, height)
        }, JsonOptions.Default));

    private static string ResourceCapturePath(string output, ResourceBinding binding, string view, string? layer)
        => Path.Combine(output, "resource-" + Slug(binding.Type) + "-" + Slug(binding.Id) + "-" + binding.Sha256.Substring(7, 12) + "--" + (layer is null ? Slug(view) : "layer-" + Slug(layer)) + ".png");

    private static bool ColdVerificationDue(string capturePath, string sidecarPath, JsonElement root)
    {
        var prior = root.TryGetProperty("reuse_count", out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt32() : 0;
        var next = checked(prior + 1);
        if (next >= ColdVerificationInterval)
        {
            ColdExpectedHashes[capturePath] = HashFile(capturePath);
            return true;
        }
        var node = JsonNode.Parse(File.ReadAllBytes(sidecarPath))?.AsObject() ?? throw new InvalidDataException("Render cache sidecar is not an object.");
        node["reuse_count"] = next;
        node["cold_verification_interval"] = ColdVerificationInterval;
        File.WriteAllText(sidecarPath, node.ToJsonString(JsonOptions.Indented));
        return false;
    }

    private static void VerifyColdCapture(string path, string freshHash)
    {
        RenderOutputWrites.WaitFor(path);
        if (!ColdExpectedHashes.TryRemove(path, out var expected))
            return;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(freshHash)))
            throw new ApiException(422, "RENDER_COLD_HASH_MISMATCH", "A periodic cold native re-render did not reproduce the cached PNG bytes.", new
            {
                path,
                expected_sha256 = expected,
                actual_sha256 = freshHash,
                interval = ColdVerificationInterval,
                renderer_fingerprint = RenderCacheVersion
            });
    }

    private static object? VerifyColdPcbCapture(string path, string freshHash, Bitmap fresh)
    {
        RenderOutputWrites.WaitFor(path);
        if (!ColdExpectedHashes.TryRemove(path, out var expected))
            return null;
        if (!File.Exists(path) || HashFile(path) != expected)
            throw new ApiException(422, "RENDER_COLD_BASELINE_CHANGED", "The cached native PNG no longer matches the exact baseline bytes scheduled for cold verification.", new
            {
                path,
                expected_sha256 = expected
            });
        if (expected == freshHash)
            return new
            {
                status = "exact",
                baseline_sha256 = expected,
                fresh_sha256 = freshHash,
                policy = NativeRenderPixelComparison.Policy
            };
        using var baseline = new Bitmap(path);
        var comparison = NativeRenderPixelComparison.Compare(DecodedRgbPixels(baseline), DecodedRgbPixels(fresh), fresh.Width, fresh.Height);
        // The cache key binds the component content, so a difference here is renderer drift
        // (AD26 frames a footprint slightly differently after a restart). The fresh capture
        // replaces the cached one and the render reports it instead of failing the batch.
        if (!comparison.Equivalent)
        {
            AutomationModule.WriteDiagnostic("render-cold-refresh", $"{path}: {comparison.Reason}, {comparison.ChangedPixels} pixel(s) changed; cache refreshed.");
            return new
            {
                status = "refreshed",
                baseline_sha256 = expected,
                fresh_sha256 = freshHash,
                comparison,
                policy = NativeRenderPixelComparison.Policy
            };
        }
        return new
        {
            status = "bounded-native-antialias",
            baseline_sha256 = expected,
            fresh_sha256 = freshHash,
            comparison,
            policy = NativeRenderPixelComparison.Policy
        };
    }

    private static int[] DecodedRgbPixels(Bitmap source)
    {
        if (source.PixelFormat is not (PixelFormat.Format32bppRgb or PixelFormat.Format32bppArgb))
            throw new ApiException(422, "RENDER_PIXEL_FORMAT_UNSUPPORTED", "Native cold comparison requires directly decoded 32-bit RGB pixels without a color-transforming redraw.", new
            {
                pixel_format = source.PixelFormat.ToString()
            });
        int width = source.Width, height = source.Height;     // Bitmap.Width/Height are GDI+ calls
        var pixels = new int[checked(width * height)];
        var rectangle = new Rectangle(0, 0, source.Width, source.Height);
        var data = source.LockBits(rectangle, ImageLockMode.ReadOnly, source.PixelFormat);
        try
        {
            for (var y = 0; y < height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), pixels, y * width, width);
        }
        finally { source.UnlockBits(data); }
        return pixels;
    }

    private static void RequireTypedRenderBounds(DXP.IRect destination, DXP.IRect source, int width, int height)
    {
        if (destination is not DXP.Rect destinationRect || source is not DXP.Rect sourceRect)
            throw new ApiException(422, "RENDER_TO_DC_TYPED_BOUNDS_UNSUPPORTED", "RenderToDC frame bounds must use Altium's concrete typed DXP.Rect carrier.", new
            {
                destination_type = destination.GetType().FullName,
                source_type = source.GetType().FullName,
                max_attempts = RenderToDcMaxAttempts,
                retry_policy = RenderCacheVersion
            });
        var destinationValid = destinationRect.Right > destinationRect.Left && destinationRect.Bottom > destinationRect.Top;
        var sourceValid = sourceRect.Right > sourceRect.Left && sourceRect.Bottom > sourceRect.Top;
        if (width <= 0 || height <= 0 || !destinationValid || !sourceValid)
            throw new ApiException(422, "RENDER_TO_DC_TYPED_BOUNDS_EMPTY", "RenderToDC frames require non-empty typed source and destination rectangles.", new
            {
                width,
                height,
                destination = new
                {
                    destinationRect.Left,
                    destinationRect.Top,
                    destinationRect.Right,
                    destinationRect.Bottom
                },
                source = new
                {
                    sourceRect.Left,
                    sourceRect.Top,
                    sourceRect.Right,
                    sourceRect.Bottom
                },
                max_attempts = RenderToDcMaxAttempts,
                retry_policy = RenderCacheVersion
            });
    }

    private static bool TryCachedResourceCaptures(string documentPath, string output, ResourceBinding binding, string[] views, string[] layers, int width, int height, out CaptureResult[] captures)
    {
        RenderOutputWrites.Flush();
        var result = new List<CaptureResult>();
        // Without the board a stack-layer request (name, Mid-Layer n, L<n>) has no copper position, so it
        // cannot name its name-L<n> file: only fixed display layers replay from the resource cache.
        if (layers.Any(value => FixedLayerName(value) is null))
        {
            captures = [];
            return false;
        }
        foreach (var item in views.Select(value => (view: value, layer: (string?)null)).Concat(layers.Select(value => (view: "2d", layer: (string?)value))))
        {
            var path = ResourceCapturePath(output, binding, item.view, item.layer);
            var sidecar = path + ".json";
            var key = ResourceCacheKey(documentPath, binding, item.view, item.layer, width, height);
            if (!File.Exists(path) || !File.Exists(sidecar))
            {
                captures = [];
                return false;
            }
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(sidecar));
                var root = document.RootElement;
                if (root.GetProperty("cache_key").GetString() != key || root.GetProperty("renderer_fingerprint").GetString() != ResourceRenderer(item.view, item.layer, width, height))
                {
                    captures = [];
                    return false;
                }
                var stored = root.GetProperty("result").Deserialize<CaptureResult>(JsonOptions.Default);
                if (stored is null || HashFile(path) != stored.sha256 || ColdVerificationDue(path, sidecar, root))
                {
                    captures = [];
                    return false;
                }
                result.Add(stored with
                {
                    path = path,
                    cache = "hit"
                });
            }
            catch (Exception error) { AutomationModule.WriteDiagnostic("resource-render-cache-miss", $"Ignoring invalid resource render cache sidecar {sidecar}: {error}"); captures = []; return false; }
        }
        captures = result.ToArray();
        return true;
    }

    private static CaptureResult[] StoreResourceCaptures(string documentPath, string output, ResourceBinding binding, List<object> values, string[] views, string[] layers, ResolvedPcbLayer[]? resolvedLayers, int width, int height)
    {
        RenderOutputWrites.Flush();
        var native = values.Select(value => value as CaptureResult ?? throw new ApiException(500, "RESOURCE_CAPTURE_TYPE_INVALID", value.GetType().FullName ?? value.GetType().Name)).ToArray();
        if (native.Length != views.Length + layers.Length || layers.Length > 0 && resolvedLayers?.Length != layers.Length)
            throw new ApiException(500, "RESOURCE_CAPTURE_COUNT_INVALID", "Native resource capture count does not match the requested view/layer set.");
        var result = new List<CaptureResult>();
        for (var index = 0; index < native.Length; index++)
        {
            var capture = native[index];
            // Layer captures follow the views in request order; stack layers file under name-L<n> so two
            // stack names that slug alike (GND/PWR, GND PWR) never share one resource file.
            var fileLayer = capture.layer;
            if (index >= views.Length)
            {
                var resolved = resolvedLayers![index - views.Length];
                if (capture.layer != resolved.Name)
                    throw new ApiException(500, "RESOURCE_CAPTURE_COUNT_INVALID", $"Resource layer capture {capture.layer} does not match resolved layer {resolved.Name}.");
                fileLayer = RenderLayerResolver.FileLayer(resolved.Name, resolved.Match, resolved.CopperIndex);
            }
            var path = ResourceCapturePath(output, binding, capture.view, fileLayer);
            var key = ResourceCacheKey(documentPath, binding, capture.view, fileLayer, width, height);
            var freshHash = HashFile(capture.path);
            VerifyColdCapture(path, freshHash);
            File.Copy(capture.path, path, true);
            var stored = capture with
            {
                name = binding.Id,
                path = path,
                sha256 = freshHash,
                cache = "miss"
            };
            File.WriteAllText(path + ".json", JsonSerializer.Serialize(new
            {
                cache_key = key,
                document_key = HashText(Path.GetFullPath(documentPath).ToUpperInvariant()),
                resource = new
                {
                    type = binding.Type,
                    id = binding.Id,
                    sha256 = binding.Sha256,
                    selected_unique_ids = binding.SelectedUniqueIds
                },
                view = capture.view,
                layer = capture.layer,
                renderer_fingerprint = ResourceRenderer(capture.view, capture.layer, width, height),
                reuse_count = 0,
                cold_verification_interval = ColdVerificationInterval,
                result = stored
            }, JsonOptions.Indented));
            result.Add(stored);
        }
        return result.ToArray();
    }

    private static object ResourceRenderResult(bool pcb, bool sch, string path, string sourceHash, ResourceBinding binding, CaptureResult[] captures, object? pixelMapping, bool cacheOnly)
        => new
        {
            status = "succeeded",
            kind = pcb ? "PcbDoc" : sch ? "SchDoc" : "PCBDwf",
            path,
            source_sha256 = sourceHash,
            focus = "managed-resource",
            resource = new
            {
                type = binding.Type,
                id = binding.Id,
                sha256 = binding.Sha256,
                selected_unique_ids = binding.SelectedUniqueIds
            },
            capture_count = captures.Length,
            captures,
            pixel_mapping = pixelMapping,
            cache = new
            {
                all_hits = cacheOnly,
                altium_object_model_access = !cacheOnly,
                invalidation = "document/resource/view/renderer exact key; resource SHA-256 changes only"
            },
            panel_suppression = new
            {
                sdk_panels = 0,
                floating_window_count = 0,
                restored_on_scope_exit = true
            },
            layer_render_mode = captures.Any(value => value.layer is not null) ? "Altium configured native Single-Layer Mode with typed current-layer/visibility gates" : null,
            capture_backend = pcb ? "IPCB_GraphicalView.RenderToDC" : "native editor canvas",
            authority = cacheOnly ? "verified content-addressed exact-bound native capture replay; no Altium object-model access" : pcb ? "Altium exact-resolution temporary viewport, typed native selection and resource-bound cache" : "Altium native editor canvas, typed native selection and resource-bound cache"
        };

    private static bool TryCachedCapture(string sourceHash, string output, string name, int part, string view, string? layer, int width, int height, out CaptureResult result)
    {
        RenderOutputWrites.Flush();
        var slug = Slug(name) + (part > 0 ? $"--part-{part}" : "") + "--" + (layer is null ? Slug(view) : "layer-" + Slug(layer));
        var path = Path.Combine(output, slug + ".png");
        var sidecar = path + ".json";
        var key = CaptureCacheKey(sourceHash, name, part, view, layer, width, height);
        if (File.Exists(path) && File.Exists(sidecar))
            try
            {
                using var old = JsonDocument.Parse(File.ReadAllText(sidecar));
                if (old.RootElement.GetProperty("cache_key").GetString() == key && !ColdVerificationDue(path, sidecar, old.RootElement))
                {
                    result = new(name, part, view, layer, path, HashFile(path), "hit", true, width: width, height: height);
                    return true;
                }
            }
            catch (Exception error) { AutomationModule.WriteDiagnostic("render-cache-miss", $"Ignoring invalid render cache sidecar {sidecar}: {error}"); }
        result = null!;
        return false;
    }

    private static CaptureResult CaptureStable(IClient client, string source, string sourceHash, string output, string name, int part, string view, string? layer, int width, int height, bool force, string editor, object? cameraState = null, bool requireUnobscured = true)
    {
        using var profSpan = Prof.Span("render.capture_stable");
        QuietGate.BeforeVisualWork();   // a capture never sees a frozen canvas
        FrozenScreenScope.ThawActive();   // a screen copy needs the window to repaint
        var slug = Slug(name) + (part > 0 ? $"--part-{part}" : "") + "--" + (layer is null ? Slug(view) : "layer-" + Slug(layer));
        var path = Path.Combine(output, slug + ".png");
        var key = CaptureCacheKey(sourceHash, name, part, view, layer, width, height);
        var sidecar = path + ".json";
        if (!force && TryCachedCapture(sourceHash, output, name, part, view, layer, width, height, out var cached))
            return cached with
            {
                camera_state = cameraState
            };
        string? previousHash = null;
        var frames = 0;
        Rectangle bounds = default;
        int outWidth = width, outHeight = height;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            System.Windows.Forms.Application.DoEvents();
            if (attempt > 0)
                Thread.Sleep(4);
            var canvas = EditorCanvasOf(client, editor);
            bounds = canvas.Rect;
            // A SchDoc canvas keeps its own aspect ratio (fitted inside width x height): no letterbox bands (S8 capture-obscured).
            (outWidth, outHeight) = editor.Equals("schdoc", StringComparison.OrdinalIgnoreCase) ? SchRegionMath.FitInside(bounds.Width, bounds.Height, width, height) : (width, height);
            var bytes = Capture(bounds, outWidth, outHeight);
            frames++;
            var hash = HashBytes(bytes);
            if (hash == previousHash)
            {
                // N2 (recheck 2026-12-03): a screen-area copy is only the document when nothing covers the canvas.
                // Skipped only when a vector export of the same document already ships (the PNG is then a preview).
                if (requireUnobscured)
                    RequireCanvasUnobscured(canvas, editor, name);
                VerifyColdCapture(path, hash);
                File.WriteAllBytes(path, bytes);
                var result = new CaptureResult(name, part, view, layer, path, hash, "miss", true, 2, frames, outWidth, outHeight, new
                {
                    bounds.X,
                    bounds.Y,
                    bounds.Width,
                    bounds.Height
                }, cameraState);
                File.WriteAllText(sidecar, JsonSerializer.Serialize(new
                {
                    cache_key = key,
                    reuse_count = 0,
                    cold_verification_interval = ColdVerificationInterval,
                    result
                }, JsonOptions.Indented));
                return result;
            }
            previousHash = hash;
        }
        throw new ApiException(422, "RENDER_DID_NOT_STABILIZE", $"{name} {view} did not produce two identical native frames.");
    }

    // seedFrameHash: the equality hash of the fit's last frame, rendered at this camera with nothing but reads in
    // between; it counts as the first of the two identical frames (one RenderToDC call fewer per capture).
    private static CaptureResult CaptureStablePcb(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, string source, string sourceHash, string output, string name, string view, string? layer, int width, int height, object? cameraState = null, string? fileLayer = null, string? seedFrameHash = null) =>
        CaptureStablePcbPending(graphical, destinationRect, sourceRect, source, sourceHash, output, name, view, layer, width, height, cameraState, fileLayer, seedFrameHash, deferEncode: false).Join();

    // deferEncode: the PNG is encoded, hashed and written (with its sidecar) on the encode lane while Altium renders
    // the next item; the stability check uses the frame's fast equality hash only. A capture with a cold
    // verification pending (it needs the fresh bitmap) is encoded here as before.
    private static PendingCapture CaptureStablePcbPending(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, string source, string sourceHash, string output, string name, string view, string? layer, int width, int height, object? cameraState, string? fileLayer, string? seedFrameHash, bool deferEncode)
    {
        using var profSpan = Prof.Span("render.capture_stable_pcb");
        var restored = QuietGate.BeforeVisualWork();   // a capture never sees a frozen canvas
        if (restored)
            seedFrameHash = null;   // restoring screen updates may change what Altium draws: no seed from before
        var slug = Slug(name) + "--" + (layer is null ? Slug(view) : "layer-" + Slug(fileLayer ?? layer));
        var path = Path.Combine(output, slug + ".png");
        var key = CaptureCacheKey(sourceHash, name, 0, view, layer, width, height);
        var sidecar = path + ".json";
        var stability = new StableFrameTracker(seedFrameHash);
        if (stability.Seeded)
            JobPhases.Count("capture.seeded");
        RenderOutputWrites.WaitFor(path);
        RenderOutputWrites.WaitFor(sidecar);
        if (File.Exists(path) && File.Exists(sidecar))
        {
            var prior = JsonNode.Parse(File.ReadAllBytes(sidecar))?.AsObject() ?? throw new ApiException(422, "RENDER_CACHE_SIDECAR_INVALID", sidecar);
            if (prior["cache_key"]?.GetValue<string>() == key)
                ColdExpectedHashes.TryAdd(path, HashFile(path));
        }
        RequireTypedRenderBounds(destinationRect, sourceRect, width, height);
        for (var attempt = 0; attempt < RenderToDcMaxAttempts; attempt++)
        {
            System.Windows.Forms.Application.DoEvents();
            if (attempt > 0)
                Thread.Sleep(4);
            JobPhases.Mark("render2d.capture_other");
            using var frame = RenderPcbFrame(graphical, destinationRect, sourceRect, width, height);
            JobPhases.Mark("render2d.frame");
            if (stability.Observe(frame.PixelHash))
            {
                var frames = stability.Frames;
                if (deferEncode && !ColdExpectedHashes.ContainsKey(path))
                    return EncodeOnLane(frame, path, sidecar, key, name, view, layer, frames, width, height, cameraState);
                var bytes = EncodePng(frame.Bitmap);
                JobPhases.Mark("render2d.encode");
                var fileHash = HashBytes(bytes);
                var coldVisual = VerifyColdPcbCapture(path, fileHash, frame.Bitmap);
                RenderOutputWrites.WriteAllBytes(path, bytes);   // pipelined: Altium renders the next item meanwhile
                var result = new CaptureResult(name, 0, view, layer, path, fileHash, "miss", true, 2, frames, width, height, new
                {
                    typed_destination_bounds = true,
                    typed_source_bounds = true,
                    retry_policy = RenderCacheVersion,
                    max_attempts = RenderToDcMaxAttempts
                }, cameraState, "IPCB_GraphicalView.RenderToDC", coldVisual);
                RenderOutputWrites.WriteAllText(sidecar, JsonSerializer.Serialize(new
                {
                    cache_key = key,
                    reuse_count = 0,
                    cold_verification_interval = ColdVerificationInterval,
                    result
                }, JsonOptions.Indented));
                return new PendingCapture(result, frame.PixelHash);
            }
        }
        throw new ApiException(422, "RENDER_TO_DC_DID_NOT_STABILIZE", $"{name} {view} did not produce two identical Altium RenderToDC frames.", new
        {
            sampled_frames = stability.Frames
        });
    }

    // UI thread: take the frame's pixel copy (the bitmap goes back to its pool) and queue the encode. Lane: encode,
    // hash, write the PNG and its sidecar (same bytes as the inline path), then complete the capture.
    private static PendingCapture EncodeOnLane(PcbFrame frame, string path, string sidecar, string key, string name, string view, string? layer, int frames, int width, int height, object? cameraState)
    {
        var pending = new PendingCapture(frame.PixelHash);
        var check = Interlocked.Exchange(ref verifyNextDeferredEncode, 0) == 1 ? EncodePng(frame.Bitmap) : null;
        var stride = frame.Stride;
        float dpiX = frame.Bitmap.HorizontalResolution, dpiY = frame.Bitmap.VerticalResolution;
        var pixels = frame.DetachPixels();
        JobPhases.Mark("render2d.encode");
        try
        {
            RenderOutputWrites.Encode(() =>
            {
                try
                {
                    byte[] bytes;
                    try { bytes = EncodePngPixels(pixels, stride, width, height, dpiX, dpiY); }
                    finally { PixelBuffers.Return(pixels); }
                    if (check is not null && !check.AsSpan().SequenceEqual(bytes))
                        throw new ApiException(422, "RENDER_PNG_ENCODE_MISMATCH", "The PNG encoded off the UI thread differs from the UI-thread encoding of the same frame.", new
                        {
                            path,
                            ui_thread_sha256 = HashBytes(check),
                            lane_sha256 = HashBytes(bytes)
                        });
                    var fileHash = HashBytes(bytes);
                    RenderOutputWrites.WriteAllBytes(path, bytes);   // pipelined: Altium renders the next item meanwhile
                    var result = new CaptureResult(name, 0, view, layer, path, fileHash, "miss", true, 2, frames, width, height, new
                    {
                        typed_destination_bounds = true,
                        typed_source_bounds = true,
                        retry_policy = RenderCacheVersion,
                        max_attempts = RenderToDcMaxAttempts
                    }, cameraState, "IPCB_GraphicalView.RenderToDC", null);
                    RenderOutputWrites.WriteAllText(sidecar, JsonSerializer.Serialize(new
                    {
                        cache_key = key,
                        reuse_count = 0,
                        cold_verification_interval = ColdVerificationInterval,
                        result
                    }, JsonOptions.Indented));
                    pending.Complete(result);
                }
                catch (Exception error)
                {
                    pending.Fail(error);
                    throw;   // the lane fails the job at its flush
                }
            }, pixels.LongLength, path, sidecar);
        }
        catch (Exception error)
        {
            pending.Fail(error);
            throw;
        }
        return pending;
    }

    private static CaptureResult CaptureStableSchComponent(SCH.ISch_ServerInterface server, SCH.ISch_Component component, string source, string sourceHash, string output, string name, int part, int width, int height)
    {
        using var profSpan = Prof.Span("render.capture_stable_sch");
        QuietGate.BeforeVisualWork();   // a capture never sees a frozen canvas
        var slug = Slug(name) + $"--part-{part}--2d";
        var path = Path.Combine(output, slug + ".png");
        var key = CaptureCacheKey(sourceHash, name, part, "2d", null, width, height);
        var sidecar = path + ".json";
        string? previousHash = null;
        var frames = 0;
        for (var attempt = 0; attempt < 6; attempt++)
        {
            System.Windows.Forms.Application.DoEvents();
            using var frame = RenderSchComponentFrame(server, component, part, width, height);
            frames++;
            if (frame.PixelHash == previousHash)
            {
                var bytes = EncodePng(frame.Bitmap);
                var fileHash = HashBytes(bytes);
                VerifyColdCapture(path, fileHash);
                RenderOutputWrites.WriteAllBytes(path, bytes);   // pipelined: Altium renders the next item meanwhile
                var result = new CaptureResult(name, part, "2d", null, path, fileHash, "miss", true, 2, frames, width, height, null, null, "ISch_ServerInterface.PaintLoadedComponentThumbnail");
                RenderOutputWrites.WriteAllText(sidecar, JsonSerializer.Serialize(new
                {
                    cache_key = key,
                    reuse_count = 0,
                    cold_verification_interval = ColdVerificationInterval,
                    result
                }, JsonOptions.Indented));
                return result;
            }
            previousHash = frame.PixelHash;
        }
        throw new ApiException(422, "SCH_NATIVE_RENDER_DID_NOT_STABILIZE", $"{name} part {part} did not produce two identical native schematic frames.", new
        {
            sampled_frames = frames
        });
    }

    // A rendered frame: the bitmap (for the PNG encoder), one copy of its pixel rows (for the equality hash and the
    // bounds scan) and the equality hash. Bitmap and pixel buffer go back to their pools on Dispose.
    private sealed class PcbFrame(Bitmap bitmap, byte[] pixels, int stride, string pixelHash, bool pooledBitmap) : IDisposable
    {
        private bool disposed, pixelsDetached;
        public Bitmap Bitmap { get; } = bitmap; public byte[] Pixels { get; } = pixels; public int Stride { get; } = stride; public string PixelHash { get; } = pixelHash;
        /// <summary>Hand the pixel copy to the PNG encode lane: Dispose no longer returns it to the pool.</summary>
        public byte[] DetachPixels()
        {
            pixelsDetached = true;
            return Pixels;
        }
        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (!pixelsDetached)
                PixelBuffers.Return(Pixels);
            if (pooledBitmap)
                FrameBitmaps.Return(Bitmap);
            else
                Bitmap.Dispose();
        }
    }

    private static readonly FramePool<byte[]> PixelBuffers = new(3);
    private static readonly FramePool<Bitmap> FrameBitmaps = new(2, bitmap => bitmap.Dispose());
    // Equality hash of the last PCB frame rendered: the stale-frame guard of the one-frame fits (a frame identical to
    // the one before a camera change may predate the change).
    private static string? lastPcbFrameHash;

    private static PcbFrame RenderPcbFrame(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, int width, int height)
    {
        using var profSpan = Prof.Span("render.pcb_frame");
        Bitmap bitmap;
        using (Prof.Span("frame.alloc_clear"))
            bitmap = FrameBitmaps.Rent(value => value.Width == width && value.Height == height, () => new Bitmap(width, height, PixelFormat.Format32bppRgb));
        try
        {
            using var graphics = Graphics.FromImage(bitmap);
            using (Prof.Span("frame.alloc_clear"))
                graphics.Clear(Color.Black);
            var dc = graphics.GetHdc();
            try
            {
                using var renderSpan = Prof.Span("frame.render_to_dc");
                graphical.RenderToDC(unchecked((ulong)(long)dc), width, height, destinationRect, sourceRect);
            }
            finally { graphics.ReleaseHdc(dc); }
        }
        catch
        {
            FrameBitmaps.Return(bitmap);
            throw;
        }
        var frame = HashNativeFrame(bitmap, width, height, true);
        lastPcbFrameHash = frame.PixelHash;
        return frame;
    }

    private static object RenderPcbVector(PCB.IPCB_GraphicalView graphical, DXP.IRect destinationRect, DXP.IRect sourceRect, string source, string sourceHash, string output, string name, string? layer, int width, int height, PCB.IPCB_LibComponent? component)
    {
        using var profSpan = Prof.Span("render.pcb_vector");
        if (component is null)
            throw new ApiException(422, "PCB_VECTOR_COMPONENT_UNAVAILABLE", "Native semantic linkage requires the selected PcbLib component.", new
            {
                name,
                layer
            });
        var page = LibraryActions.InspectPcbPrimitives(component, 0, 5000);
        if (page.Items.Length != page.Total)
            throw new ApiException(422, "PCB_VECTOR_SEMANTIC_TRUNCATED", "A footprint exceeds the bounded native vector semantic manifest.", new
            {
                name,
                layer,
                total = page.Total,
                limit = 5000
            });
        var slug = Slug(name) + "--" + (layer is null ? "2d" : "layer-" + Slug(layer));
        var semanticPath = Path.Combine(output, slug + ".native-ir.json");
        var semanticBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "org.etch.altium-pcblib-render-ir",
            version = "1.0.0",
            source_path = source,
            source_sha256 = sourceHash,
            footprint = name,
            view = "2d",
            layer,
            viewport = new
            {
                width,
                height
            },
            primitive_count = page.Total,
            primitives = page.Items,
            authority = "typed IPCB_LibComponent primitive iteration captured in the same native render state"
        }, JsonOptions.Indented);
        File.WriteAllBytes(semanticPath, semanticBytes);
        return new
        {
            name,
            part = 0,
            view = "2d",
            layer,
            semantic = new
            {
                format = "json",
                path = semanticPath,
                sha256 = HashBytes(semanticBytes),
                bytes = semanticBytes.LongLength,
                width,
                height,
                source_sha256 = sourceHash,
                primitive_count = page.Total,
                schema = "org.etch.altium-pcblib-render-ir",
                backend = "typed IPCB_LibComponent primitive iteration",
                authority = "Altium native typed footprint objects and exact internal-unit geometry"
            }
        };
    }

    private static PcbFrame RenderSchComponentFrame(SCH.ISch_ServerInterface server, SCH.ISch_Component component, int part, int width, int height)
    {
        using var profSpan = Prof.Span("render.sch_frame");
        // PaintLoadedComponentThumbnail fits large symbols almost flush to the
        // bitmap edge.  Ask Altium to paint a smaller native canvas and place
        // that bitmap unscaled in the requested frame.  This preserves the
        // native pen/text rasterization while guaranteeing review-safe space
        // around every symbol; scaling an already-painted bitmap would change
        // line weight and make the PNG disagree with Altium's editor.
        var margin = Math.Max(24, (int)Math.Ceiling(Math.Min(width, height) * 0.025));
        var nativeWidth = width - margin * 2;
        var nativeHeight = height - margin * 2;
        if (nativeWidth < 1 || nativeHeight < 1)
            throw new ApiException(400, "SCH_RENDER_FRAME_TOO_SMALL", "The requested schematic render cannot accommodate its safety frame.", new
            {
                width,
                height,
                margin
            });
        ulong value;
        try
        {
            value = SCH.ISch_ServerInterfaceHelper.PaintLoadedComponentThumbnail(server, component, part, nativeWidth, nativeHeight);
        }
        catch (OverflowException)
        {
            // The COM server declares HBITMAP as unsigned 32-bit, but may
            // return a VT_I4 with its high bit set. The generated interop then
            // overflows while coercing it to UInt32. Late-bound invocation
            // preserves the signed bits so they can be reinterpreted safely.
            try
            {
                var raw = server.GetType().InvokeMember("PaintLoadedComponentThumbnail", BindingFlags.InvokeMethod, null, server, new object[] { component, part, nativeWidth, nativeHeight });
                value = raw switch
                {
                    int signed => unchecked((uint)signed),
                    uint unsigned => unsigned,
                    long signed => unchecked((ulong)signed),
                    ulong unsigned => unsigned,
                    _ => throw new InvalidOperationException($"Unexpected native bitmap handle type {raw?.GetType().FullName ?? "null"}.")
                };
            }
            catch (Exception error) { throw new ApiException(422, "SCH_NATIVE_PAINT_LATE_BOUND_FAILED", error.Message, new { part, width, height, native_width = nativeWidth, native_height = nativeHeight, error = error.ToString() }); }
        }
        catch (Exception error) { throw new ApiException(422, "SCH_NATIVE_PAINT_CALL_FAILED", error.Message, new { part, width, height, native_width = nativeWidth, native_height = nativeHeight, error = error.ToString() }); }
        if (value == 0)
            throw new ApiException(422, "SCH_NATIVE_RENDER_FAILED", "Altium returned no bitmap from its native schematic component painter.", new
            {
                part,
                width,
                height,
                native_width = nativeWidth,
                native_height = nativeHeight
            });
        var handle = new IntPtr(unchecked((long)value));
        Bitmap bitmap;
        try
        {
            Bitmap native;
            try
            {
                native = Image.FromHbitmap(handle);
            }
            catch (Exception error) { throw new ApiException(422, "SCH_NATIVE_BITMAP_OPEN_FAILED", error.Message, new { part, width, height, handle = value, error = error.ToString() }); }
            using (native)
            {
                if (native.Width != nativeWidth || native.Height != nativeHeight)
                    throw new ApiException(422, "SCH_NATIVE_RENDER_SIZE_MISMATCH", "Altium's schematic painter returned an unexpected bitmap size.", new
                    {
                        requested = new
                        {
                            width = nativeWidth,
                            height = nativeHeight
                        },
                        actual = new
                        {
                            native.Width,
                            native.Height
                        }
                    });
                bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
                using var graphics = Graphics.FromImage(bitmap);
                graphics.Clear(native.GetPixel(0, 0));
                graphics.DrawImageUnscaled(native, margin, margin);
            }
        }
        finally { DeleteObject(handle); }
        return HashNativeFrame(bitmap, width, height);
    }

    private static PcbFrame HashNativeFrame(Bitmap bitmap, int width, int height, bool pooledBitmap = false)
    {
        using var profSpan = Prof.Span("frame.copy_hash");
        byte[]? pixels = null;
        try
        {
            var rectangle = new Rectangle(0, 0, width, height);
            var data = bitmap.LockBits(rectangle, ImageLockMode.ReadOnly, PixelFormat.Format32bppRgb);
            int stride;
            try
            {
                stride = Math.Abs(data.Stride);
                var length = stride * height;
                pixels = PixelBuffers.Rent(value => value.Length == length, () => new byte[length]);
                Marshal.Copy(data.Scan0, pixels, 0, length);
            }
            finally { bitmap.UnlockBits(data); }
            // Only ever compared for equality with another frame: a fast non-cryptographic hash over every byte.
            return new PcbFrame(bitmap, pixels, stride, FrameHash.Of(pixels), pooledBitmap);
        }
        catch
        {
            if (pixels is not null)
                PixelBuffers.Return(pixels);
            if (pooledBitmap)
                FrameBitmaps.Return(bitmap);
            else
                bitmap.Dispose();
            throw;
        }
    }

    private static byte[] EncodePng(Bitmap bitmap)
    {
        using var profSpan = Prof.Span("image.encode_png");
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    // The PNG of a frame's pixel copy, encoded off the UI thread: a fresh bitmap of the frame's size, pixel format
    // (32bpp RGB) and resolution, the copied rows, and the same GDI+ PNG encoder, so the bytes equal EncodePng of the
    // frame's own bitmap. The first deferred capture of every batch checks exactly that (RENDER_PNG_ENCODE_MISMATCH).
    private static byte[] EncodePngPixels(byte[] pixels, int stride, int width, int height, float dpiX, float dpiY)
    {
        using var profSpan = Prof.Span("image.encode_png_lane");
        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppRgb);
        bitmap.SetResolution(dpiX, dpiY);
        var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.WriteOnly, PixelFormat.Format32bppRgb);
        try
        {
            if (data.Stride != stride)
                throw new ApiException(422, "RENDER_PNG_STRIDE_MISMATCH", "The encode bitmap's row stride differs from the frame copy.", new { frame_stride = stride, bitmap_stride = data.Stride });
            Marshal.Copy(pixels, 0, data.Scan0, stride * height);
        }
        finally { bitmap.UnlockBits(data); }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }

    // 1 = the next deferred capture also encodes on the UI thread and the lane compares the bytes (once per batch).
    private static int verifyNextDeferredEncode;

    /// <summary>A capture whose PNG may still be encoding: <see cref="Join"/> returns its result (PNG sha256) once
    /// the encode lane has encoded, hashed and queued the writes of the PNG and its sidecar.</summary>
    private sealed class PendingCapture
    {
        private readonly TaskCompletionSource<CaptureResult> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal PendingCapture(string? frameHash) => FrameHash = frameHash;
        internal PendingCapture(CaptureResult result, string? frameHash) : this(frameHash) => done.SetResult(result);
        /// <summary>The frame's equality hash (equal pixels give equal PNG bytes); null for a cached capture.</summary>
        internal string? FrameHash { get; }
        internal void Complete(CaptureResult result) => done.TrySetResult(result);
        internal void Fail(Exception error) => done.TrySetException(error);
        internal CaptureResult Join()
        {
            if (done.Task.IsCompleted)
                return done.Task.GetAwaiter().GetResult();
            using var profSpan = Prof.Span("image.encode_join");
            return done.Task.GetAwaiter().GetResult();
        }
    }

    // Same image: equal frame hashes confirmed by equal PNG hashes; a cached side has only its PNG hash.
    private static bool SameImage(PendingCapture a, PendingCapture b)
    {
        if (a.FrameHash is not null && b.FrameHash is not null && a.FrameHash != b.FrameHash)
            return false;
        return a.Join().sha256 == b.Join().sha256;
    }

    /// <summary>The editor canvas rectangle (screen px), the class of the window it was taken from, and that HWND
    /// (for the windowless AD26 SchDoc layout: the TDocumentForm the canvas was detected in).</summary>
    private sealed record EditorCanvas(Rectangle Rect, string Class, IntPtr Handle);

    private static Rectangle EditorBounds(IClient client, string editor) => EditorCanvasOf(client, editor).Rect;

    // The PCB editor's view window (TPCBView_GraphicalForm), never the main window; zero when it is not found, and
    // then nothing is frozen.
    private static IntPtr PcbEditorViewWindow(IClient client)
    {
        try
        {
            var handle = EditorCanvasOf(client, "pcblib").Handle;
            return handle == AutomationModule.MainWindowHandle ? IntPtr.Zero : handle;
        }
        catch (ApiException) { return IntPtr.Zero; }
    }

    private static EditorCanvas EditorCanvasOf(IClient client, string editor)
    {
        if (editor.Equals("draftsman", StringComparison.OrdinalIgnoreCase))
        {
            var handle = ReOverlay.Require(o => o.Draftsman, "draftsman.editor_canvas").EditorHandle(client);
            if (handle == IntPtr.Zero || !IsWindowVisible(handle))
                throw new ApiException(422, "EDITOR_CANVAS_NOT_FOUND", "Draftsman did not expose a visible native editor handle.");
            GetClientRect(handle, out var nativeRect);
            var screen = new NativePoint();
            ClientToScreen(handle, ref screen);
            var result = new Rectangle(screen.X, screen.Y, nativeRect.Right, nativeRect.Bottom);
            if (result.Width < 400 || result.Height < 250)
                throw new ApiException(422, "EDITOR_CANVAS_INVALID", "Draftsman native editor handle is too small.", new
                {
                    result.Width,
                    result.Height
                });
            return new EditorCanvas(result, "Draftsman", handle);
        }
        var candidates = new List<(Rectangle Rect, string Class, IntPtr Handle)>();
        var roots = new List<IntPtr>();
        EnumWindows((handle, _) => { GetWindowThreadProcessId(handle, out var pid); if (pid == Environment.ProcessId) roots.Add(handle); return true; }, IntPtr.Zero);
        void Add(IntPtr handle)
        {
            if (!IsWindowVisible(handle))
                return;
            var name = new StringBuilder(256);
            GetClassName(handle, name, name.Capacity);
            GetClientRect(handle, out var rect);
            var point = new NativePoint();
            ClientToScreen(handle, ref point);
            var box = new Rectangle(point.X, point.Y, rect.Right, rect.Bottom);
            if (box.Width >= 400 && box.Height >= 250)
                candidates.Add((box, name.ToString(), handle));
        }
        foreach (var root in roots)
        {
            Add(root);
            EnumChildWindows(root, (handle, _) => { Add(handle); return true; }, IntPtr.Zero);
        }
        var match = candidates.Where(value => editor.StartsWith("pcb", StringComparison.OrdinalIgnoreCase) ? value.Class.Equals("TPCBView_GraphicalForm", StringComparison.OrdinalIgnoreCase) : value.Class.Equals("SchView", StringComparison.OrdinalIgnoreCase)).OrderByDescending(value => value.Rect.Width * value.Rect.Height).FirstOrDefault();
        if (match.Rect.Width == 0 && editor.Equals("schdoc", StringComparison.OrdinalIgnoreCase))
        {
            // AD26's document schematic editor can be a windowless surface
            // painted directly into TDocumentForm. In that layout no SchView
            // HWND exists. Detect the largest bright schematic canvas within
            // the native Altium form; this crops only native pixels and does
            // not infer or redraw any schematic content.
            var form = candidates.Where(value => value.Class.Equals("TDocumentForm", StringComparison.OrdinalIgnoreCase)).OrderByDescending(value => value.Rect.Width * value.Rect.Height).FirstOrDefault();
            if (form.Rect.Width > 0)
                match = (DetectSchematicCanvas(form.Rect), "TDocumentForm/windowless-SchDoc", form.Handle);
        }
        if (match.Rect.Width == 0)
            throw new ApiException(422, "EDITOR_CANVAS_NOT_FOUND", $"No {editor} editor canvas found.", new
            {
                roots = roots.Select(value => value.ToInt64()),
                candidates = candidates.OrderByDescending(value => value.Rect.Width * value.Rect.Height).Take(20).Select(value => new { value.Class, value.Rect.Width, value.Rect.Height })
            });
        return new EditorCanvas(match.Rect, match.Class, match.Handle);
    }

    private static Rectangle DetectSchematicCanvas(Rectangle form)
    {
        using var bitmap = new Bitmap(form.Width, form.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
            graphics.CopyFromScreen(form.Location, System.Drawing.Point.Empty, form.Size);
        const int stride = 4;
        var sampledRows = (form.Height + stride - 1) / stride;
        var sampledColumns = (form.Width + stride - 1) / stride;
        var rowBright = new int[sampledRows];
        var columnBright = new int[sampledColumns];
        // One locked read instead of a GDI+ GetPixel call per sample (same 24bpp B,G,R values).
        var data = bitmap.LockBits(new Rectangle(0, 0, form.Width, form.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        var rowBytes = Math.Abs(data.Stride);
        var screen = new byte[rowBytes * form.Height];
        try
        {
            Marshal.Copy(data.Scan0, screen, 0, screen.Length);
        }
        finally { bitmap.UnlockBits(data); }
        for (int row = 0, y = 0; y < form.Height; row++, y += stride)
            for (int column = 0, x = 0; x < form.Width; column++, x += stride)
            {
                var offset = y * rowBytes + x * 3;
                if (screen[offset + 2] < 175 || screen[offset + 1] < 175 || screen[offset] < 175)
                    continue;
                rowBright[row]++;
                columnBright[column]++;
            }
        static (int Start, int Length) Longest(bool[] values)
        {
            var bestStart = 0;
            var bestLength = 0;
            var start = 0;
            for (var index = 0; index <= values.Length; index++)
            {
                if (index < values.Length && values[index])
                    continue;
                var length = index - start;
                if (length > bestLength)
                {
                    bestStart = start;
                    bestLength = length;
                }
                start = index + 1;
            }
            return (bestStart, bestLength);
        }
        var rows = Longest(rowBright.Select(value => value >= sampledColumns * 0.55).ToArray());
        var columns = Longest(columnBright.Select(value => value >= sampledRows * 0.55).ToArray());
        var result = new Rectangle(form.X + columns.Start * stride, form.Y + rows.Start * stride, Math.Min(form.Width - columns.Start * stride, columns.Length * stride), Math.Min(form.Height - rows.Start * stride, rows.Length * stride));
        if (result.Width < 400 || result.Height < 250)
            throw new ApiException(422, "SCHEMATIC_CANVAS_DETECTION_FAILED", "AD26 exposed a windowless SchDoc surface but its native bright canvas could not be bounded.", new
            {
                form_width = form.Width,
                form_height = form.Height,
                result_width = result.Width,
                result_height = result.Height,
                rows,
                columns
            });
        return result;
    }

    private static void WaitForEditor(IClient client, string editor, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            try
            {
                EditorBounds(client, editor);
                return;
            }
            catch (ApiException) when (Environment.TickCount64 < deadline) { Pump(100); }
        }
    }
    private static void PumpUntilPcbIdle(PCB.IPCB_GraphicalView graphical, int maximumMilliseconds)
    {
        using var profSpan = Prof.Span("ui.pump_until_idle");
        var deadline = Environment.TickCount64 + maximumMilliseconds;
        var quietPasses = 0;
        do
        {
            System.Windows.Forms.Application.DoEvents();
            if (!graphical.HasRunningProcess() && !graphical.HasPausedProcess() && !graphical.InRoutingProcess())
            {
                if (++quietPasses >= 2)
                    return;
            }
            else
                quietPasses = 0;
            Thread.Sleep(1);
        } while (Environment.TickCount64 < deadline);
    }
    private static void ZoomSchematic(SCH.ISch_Document document, bool selected)
    {
        // AD26 exposes these operations directly on the native schematic
        // document.  Calling the typed operation is both faster and more
        // reliable than routing an unverified Sch:Zoom parameter string
        // through the process launcher.
        var native = (SCHInterfaces.ISchDocument)(object)document;
        if (selected)
            native.Zoom_Selected();
        else
            native.Zoom_All();
    }
    private static void EnsureMainWindow()
    {
        EnumWindows((handle, _) => { GetWindowThreadProcessId(handle, out var pid); if (pid != Environment.ProcessId) return true; var name = new StringBuilder(256); GetClassName(handle, name, name.Capacity); if (name.ToString().Equals("TDocumentForm", StringComparison.OrdinalIgnoreCase)) { ShowWindow(handle, 3); SetForegroundWindow(handle); return false; } return true; }, IntPtr.Zero);
        Pump(250);
    }
    /// <summary>N7 (recheck 2026-12-03): AD26 clamps the temporary render window to the desktop's maximum window size (test machine:
    /// 1100x1900 came back 1100x1860; 1000x1800 and 1900x1100 are created exactly). The refusal names the largest size of the
    /// same aspect ratio that fits the clamp (details.suggested), which etch render retries once with a warning.</summary>
    internal static ApiException ViewportMismatch(int width, int height, int actualWidth, int actualHeight)
    {
        // details.suggested only when strictly smaller than the request (RecheckMathCore.ViewportSuggestion): a retry at the same size cannot help.
        var suggested = ProviderData.RecheckMathCore.ViewportSuggestion(width, height, actualWidth, actualHeight);
        return new ApiException(422, "PCB_TEMPORARY_VIEWPORT_SIZE_MISMATCH",
            $"Altium clamped the native render viewport to {actualWidth}x{actualHeight} (the desktop's maximum window size); requested {width}x{height}."
            + (suggested is { } fit ? $" The largest size with this aspect ratio is {fit.Width}x{fit.Height}." : ""), new
            {
                requested = new { width, height },
                actual = new { width = actualWidth, height = actualHeight },
                suggested = suggested is { } size ? new { width = size.Width, height = size.Height } : null,
                reason = "AD26 clamps the temporary render window to the desktop's maximum window size"
            });
    }
    private sealed class TemporaryPcbViewport : IDisposable
    {
        private readonly PCB.IPCB_GraphicalView graphical;
        private bool open;
        public TemporaryPcbViewport(PCB.IPCB_GraphicalView graphical, int width, int height)
        {
            using var profSpan = Prof.Span("render.viewport_setup");
            this.graphical = graphical;
            if (!graphical.SetState_TemporaryWindow(width, height))
                throw new ApiException(422, "PCB_TEMPORARY_VIEWPORT_FAILED", "Altium rejected the requested native render viewport.", new
                {
                    width,
                    height
                });
            open = true;
            System.Windows.Forms.Application.DoEvents();
            if (!graphical.GetState_WindowSize(out var actualWidth, out var actualHeight) || actualWidth != width || actualHeight != height)
            {
                Dispose();   // the constructor throws, so no using-scope would close the temporary window
                throw ViewportMismatch(width, height, actualWidth, actualHeight);
            }
        }
        public void Dispose()
        {
            if (!open)
                return;
            open = false;
            using var profSpan = Prof.Span("render.viewport_restore");
            try
            {
                graphical.CloseState_TemporaryWindow();
                System.Windows.Forms.Application.DoEvents();
            }
            catch { }
        }
    }

    private sealed class FullPcbDisplayScope : IDisposable
    {
        private readonly PCB.IPCB_Board board; private readonly PCB.IPCB_SystemOptions options; private readonly GraphicalInterface.IPCBGraphicalViewInterface graphical; private readonly FullPcbDisplayScope? previousActive;
        private readonly bool singleLayer, showInvisible, displaySpecialStrings, showPadNets, showPadNumbers, showComponentRefPoint; private readonly double visibleGrid, bigVisibleGrid; private readonly uint workspaceColor1, workspaceColor2, gridColor1, gridColor10; private readonly PCB.TFromToDisplayMode padTypesDisplayMode;
        private readonly Dictionary<bool, ViewConfigurationSnapshot> viewConfigurations = []; private readonly bool originalThreeD;
        private readonly PCB.IPCB_GridManager gridManager; private readonly List<(PCB.IPCB_PlacementGrid Grid, bool Enabled)> grids = [];
        private readonly List<LayerVisibility> layers = []; private bool open = true;
        private List<(PCB.V7_LayerBase Layer, bool Displayed)> drcMarkerLayers = [];
        public FullPcbDisplayScope(PCB.IPCB_Board board)
        {
            using var profSpan = Prof.Span("render.display_scope_setup");
            this.board = board;
            var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
            options = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(422, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "PCB system options are unavailable.");
            graphical = (GraphicalInterface.IPCBGraphicalViewInterface)(object)(PCB.IPCB_BoardHelper.GetState_MainGraphicalView(board) ?? throw new ApiException(422, "PCB_GRAPHICAL_VIEW_UNAVAILABLE", "Altium did not expose the active PCB graphical view."));
            gridManager = PCB.IPCB_BoardExHelper.GetState_GridManager((PCB.IPCB_BoardEx)(object)board) ?? throw new ApiException(422, "PCB_GRID_MANAGER_UNAVAILABLE", "Altium did not expose the PCB/PcbLib grid manager.");
            var gridIterator = PCB.IPCB_GridManagerHelper.CreatePlacementGridIterator(gridManager);
            gridIterator.SetFilter_IncludeGrids(true);
            gridIterator.SetFilter_IncludeStaticGuides(false);
            gridIterator.SetFilter_IncludeDynamicGuides(false);
            for (var grid = PCB.IPCB_PlacementGridIteratorHelper.First(gridIterator); grid is not null; grid = PCB.IPCB_PlacementGridIteratorHelper.Next(gridIterator))
                grids.Add((grid, grid.GetProperty_Enabled()));
            singleLayer = options.GetState_SingleLayerMode();
            showInvisible = options.GetState_ShowInvisibleObjects();
            displaySpecialStrings = options.GetState_DisplaySpecialStrings();
            showPadNets = options.GetState_ShowPadNets();
            showPadNumbers = options.GetState_ShowPadNumbers();
            showComponentRefPoint = options.GetState_ShowComponentRefPoint();
            padTypesDisplayMode = PCB.IPCB_SystemOptionsHelper.GetState_PadTypesDisplayMode(options);
            workspaceColor1 = options.GetState_WorkspaceColor1();
            workspaceColor2 = options.GetState_WorkspaceColor2();
            gridColor1 = options.GetState_LayerColors((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_GridColor1"));
            gridColor10 = options.GetState_LayerColors((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_GridColor10"));
            visibleGrid = board.GetState_VisibleGridSize();
            bigVisibleGrid = board.GetState_BigVisibleGridSize();
            previousActive = activePcbDisplayScope;
            activePcbDisplayScope = this;
            try
            {
                originalThreeD = graphical.Is3D();
                ApplyProfile();
            }
            catch
            {
                // A failed constructor gets no Dispose from `using`: restore what was already changed here.
                Dispose();
                throw;
            }
        }
        private void ApplyProfile()
        {
            CaptureView(graphical, originalThreeD);
            options.SetState_SingleLayerMode(false);
            options.SetState_ShowInvisibleObjects(false);
            PCB.IPCB_SystemOptionsHelper.SetState_PadTypesDisplayMode(options, AltiumEnum.Value<PCB.TFromToDisplayMode>("eFromToDisplayMode_Automatic"));
            options.SetState_DisplaySpecialStrings(false);
            options.SetState_ShowPadNets(false);
            options.SetState_ShowPadNumbers(false);
            options.SetState_ShowComponentRefPoint(false);
            if (options.GetState_DisplaySpecialStrings() || options.GetState_ShowPadNets() || options.GetState_ShowPadNumbers() || options.GetState_ShowComponentRefPoint())
                throw new ApiException(422, "PCB_2D_ANNOTATION_PROFILE_FAILED", "Altium did not accept the deterministic footprint annotation profile.");
            var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "PCB_LAYER_STACK_UNAVAILABLE", "PCB layer stack is unavailable.");
            foreach (var v6 in IsolationLayers.Distinct())
            {
                var layer = PCB.IPCB_LayerStack_V7Helper.GetState_LayerObject(stack, v6);
                if (layer is null)
                    continue;
                layers.Add(new LayerVisibility(layer, PCB.IPCB_LayerObject_V7Helper.GetState_IsDisplayed(layer, board), v6));
                PCB.IPCB_LayerObject_V7Helper.SetState_IsDisplayed(layer, board, true);
            }
            if (Style.DrcMarkers)
                drcMarkerLayers = ShowDrcMarkerLayers(board);
            board.Update_PCBGraphicalView(true, true);
            System.Windows.Forms.Application.DoEvents();
        }
        public void Dispose()
        {
            if (!open)
                return;
            open = false;
            using var profSpan = Prof.Span("render.display_scope_restore");
            activePcbDisplayScope = previousActive;
            // Every step runs even when an earlier one fails, and Dispose never throws: see pendingDisplayRestoreFailure.
            Exception? failure = null;
            void Step(Action restore)
            {
                try { restore(); }
                catch (Exception error) { failure ??= error; }
            }
            Step(() => options.SetState_SingleLayerMode(false));
            foreach (var state in layers)
                Step(() => PCB.IPCB_LayerObject_V7Helper.SetState_IsDisplayed(state.Layer, board, state.Displayed));
            foreach (var state in drcMarkerLayers)
                Step(() => PCB.IPCB_BoardHelper.SetState_LayerIsDisplayed(board, state.Layer, state.Displayed));
            Step(() => board.SetState_VisibleGridSize(visibleGrid));
            Step(() => board.SetState_BigVisibleGridSize(bigVisibleGrid));
            Step(() =>
            {
                gridManager.BeginUpdate();
                try
                {
                    foreach (var state in grids)
                        state.Grid.SetProperty_Enabled(state.Enabled);
                    gridManager.ResolveGridPriorities();
                }
                finally { gridManager.EndUpdate(); }
            });
            Step(() => PCB.IPCB_SystemOptionsHelper.SetState_PadTypesDisplayMode(options, padTypesDisplayMode));
            Step(() => options.SetState_DisplaySpecialStrings(displaySpecialStrings));
            Step(() => options.SetState_ShowPadNets(showPadNets));
            Step(() => options.SetState_ShowPadNumbers(showPadNumbers));
            Step(() => options.SetState_ShowComponentRefPoint(showComponentRefPoint));
            Step(() => options.SetState_WorkspaceColor1(workspaceColor1));
            Step(() => options.SetState_WorkspaceColor2(workspaceColor2));
            Step(() => options.SetState_LayerColors((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_GridColor1"), gridColor1));
            Step(() => options.SetState_LayerColors((int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_GridColor10"), gridColor10));
            Step(() => options.SetState_ShowInvisibleObjects(showInvisible));
            Step(() => options.SetState_SingleLayerMode(singleLayer));
            foreach (var snapshot in viewConfigurations.Where(value => value.Key != originalThreeD).Select(value => value.Value))
                Step(() => graphical.SetState_ViewConfiguration(snapshot.Restore()));
            if (viewConfigurations.TryGetValue(originalThreeD, out var original))
                Step(() => graphical.SetState_ViewConfiguration(original.Restore()));
            Step(() => graphical.RebuildColors());
            Step(() =>
            {
                board.Update_PCBGraphicalView(true, true);
                System.Windows.Forms.Application.DoEvents();
            });
            Step(() =>
            {
                if (options.GetState_SingleLayerMode() != singleLayer || options.GetState_ShowInvisibleObjects() != showInvisible || options.GetState_DisplaySpecialStrings() != displaySpecialStrings || options.GetState_ShowPadNets() != showPadNets || options.GetState_ShowPadNumbers() != showPadNumbers || options.GetState_ShowComponentRefPoint() != showComponentRefPoint || board.GetState_VisibleGridSize() != visibleGrid || board.GetState_BigVisibleGridSize() != bigVisibleGrid || grids.Any(state => state.Grid.GetProperty_Enabled() != state.Enabled))
                    throw new ApiException(500, "PCB_DISPLAY_RESTORE_FAILED", "Altium did not restore the pre-render PCB display profile.");
            });
            if (failure is null)
                return;
            try { AutomationModule.WriteDiagnostic("pcb-display-restore-failed", failure.ToString()); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            pendingDisplayRestoreFailure ??= failure as ApiException ?? new ApiException(500, "PCB_DISPLAY_RESTORE_FAILED", "Altium did not restore the pre-render PCB display profile.", new { error = failure.Message });
        }
        public void CaptureView(GraphicalInterface.IPCBGraphicalViewInterface value, bool threeD)
        {
            if (!viewConfigurations.ContainsKey(threeD))
                viewConfigurations[threeD] = new ViewConfigurationSnapshot(value.GetState_ViewConfiguration() ?? throw new ApiException(422, "PCB_VIEW_CONFIGURATION_UNAVAILABLE", threeD ? "3d" : "2d"));
        }
        public void DisableGrids()
        {
            gridManager.BeginUpdate();
            try
            {
                foreach (var state in grids)
                    state.Grid.SetProperty_Enabled(false);
                gridManager.ResolveGridPriorities();
            }
            finally { gridManager.EndUpdate(); }
            if (grids.Any(state => state.Grid.GetProperty_Enabled()))
                throw new ApiException(422, "PCB_GRID_DISABLE_FAILED", "Altium retained an enabled placement grid during native 2D capture.");
        }
    }

    private static void ApplyPcbRenderProfile(PCB.IPCB_Board board, GraphicalInterface.IPCBGraphicalViewInterface graphical, bool threeD)
    {
        var server = PCB.GlobalVars.PCBServer ?? throw new ApiException(503, "PCB_SERVER_UNAVAILABLE", "PCB server is unavailable.");
        var options = PCB.IPCB_ServerInterfaceHelper.GetState_SystemOptions(server) ?? throw new ApiException(422, "PCB_SYSTEM_OPTIONS_UNAVAILABLE", "PCB system options are unavailable.");
        options.SetState_SingleLayerMode(false);
        options.SetState_ShowInvisibleObjects(false);
        PCB.IPCB_SystemOptionsHelper.SetState_PadTypesDisplayMode(options, AltiumEnum.Value<PCB.TFromToDisplayMode>("eFromToDisplayMode_Automatic"));
        options.SetState_DisplaySpecialStrings(false);
        options.SetState_ShowPadNets(false);
        options.SetState_ShowPadNumbers(false);
        options.SetState_ShowComponentRefPoint(false);
        var configuration = graphical.GetState_ViewConfiguration() ?? throw new ApiException(422, "PCB_VIEW_CONFIGURATION_UNAVAILABLE", threeD ? "3d" : "2d");
        activePcbDisplayScope?.CaptureView(graphical, threeD);
        configuration.SetState_PadTypesDisplayMode(AltiumEnum.Value<RT_PCB.TFromToDisplayMode>("eFromToDisplayMode_Automatic"));
        configuration.SetState_DisplaySpecialStrings(false);
        configuration.SetState_ShowOriginMarker(false);
        configuration.SetState_ShowPadNets(false);
        configuration.SetState_ShowPadNumbers(false);
        configuration.SetState_ShowViaNets(false);
        configuration.SetState_ShowViaSpan(false);
        configuration.SetState_FromTosDisplayMode(AltiumEnum.Value<RT_PCB.TFromToDisplayMode>("eFromToDisplayMode_Hide"));
        configuration.SetState_MultiColoredConnections(false);
        configuration.SetState_ShowRooms3d(false);
        // Colours stay Altium's: the view configuration's own workspace/background, layer, 3D board, copper,
        // solder mask and silkscreen colours (and its UseSysColorsFor3D choice) are never overridden here.
        if (!threeD)
        {
            // Zero is Altium's native "no visible grid" document state. Keep
            // snap/electrical grids untouched and restore the prior visible
            // grid values when FullPcbDisplayScope exits.
            board.SetState_VisibleGridSize(0f);
            board.SetState_BigVisibleGridSize(0f);
            activePcbDisplayScope?.DisableGrids();
        }
        graphical.SetState_ViewConfiguration(configuration);
        graphical.RebuildColors();
        board.Update_PCBGraphicalView(true, true);
        System.Windows.Forms.Application.DoEvents();
        var actual = graphical.GetState_ViewConfiguration() ?? throw new ApiException(422, "PCB_VIEW_CONFIGURATION_UNAVAILABLE", threeD ? "3d" : "2d");
        if (actual.GetState_PadTypesDisplayMode() != AltiumEnum.Value<RT_PCB.TFromToDisplayMode>("eFromToDisplayMode_Automatic"))
            throw new ApiException(422, "PCB_PAD_DISPLAY_PROFILE_FAILED", "The native graphical view did not retain automatic full pad rendering.", new
            {
                system_mode = PCB.IPCB_SystemOptionsHelper.GetState_PadTypesDisplayMode(options).ToString(),
                view_mode = actual.GetState_PadTypesDisplayMode().ToString()
            });
        // A PcbLib view hard-wires DisplaySpecialStrings=true even when the
        // global option is false.  The released library contains no special
        // designator/comment primitives, so gate the mutable overlay state and
        // treat source-level removal as the authority for those strings.
        if (actual.GetState_ShowOriginMarker() || actual.GetState_ShowPadNets() || actual.GetState_ShowPadNumbers() || actual.GetState_ShowViaNets() || actual.GetState_ShowViaSpan() || options.GetState_ShowComponentRefPoint())
            throw new ApiException(422, "PCB_ANNOTATION_PROFILE_FAILED", "The native graphical view did not retain the deterministic annotation/marker profile.", new
            {
                origin_marker = actual.GetState_ShowOriginMarker(),
                component_reference_point = options.GetState_ShowComponentRefPoint(),
                pad_nets = actual.GetState_ShowPadNets(),
                pad_numbers = actual.GetState_ShowPadNumbers(),
                via_nets = actual.GetState_ShowViaNets(),
                via_span = actual.GetState_ShowViaSpan()
            });
    }

    private sealed class PanelScope(DXP.IGUIManager? gui) : IDisposable
    {
        private readonly HashSet<string> hidden = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<IntPtr> hiddenWindows = [];
        public string[] HiddenSdkPanels => [.. hidden.OrderBy(value => value, StringComparer.OrdinalIgnoreCase)];
        public int HiddenFloatingWindowCount => hiddenWindows.Count;
        public void HideVisible()
        {
            if (gui is not null)
            {
                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Messages","MessagesPanel","DXPMessages","SCH List","SCHList",
                    "SCH Filter","SCHFilter","Properties","Projects","Navigator"
                };
                try
                {
                    var focused = gui.GetFocusedPanelName();
                    if (!string.IsNullOrWhiteSpace(focused))
                        candidates.Add(focused);
                }
                catch { }
                foreach (var name in candidates)
                    try
                    {
                        if (!gui.IsPanelValidInCurrentForm(name) || !gui.IsPanelVisibleInCurrentForm(name))
                            continue;
                        gui.SetPanelVisibleInCurrentForm(name, false);
                        hidden.Add(name);
                    }
                    catch { }
            }
            // Some AD26 list panels are floating native tool windows rather
            // than registered IGUIManager panels.  After exhausting the SDK
            // panel API, suppress only these exact Altium-owned captions and
            // restore the same HWNDs at scope exit. No input is simulated.
            void Inspect(IntPtr handle)
            {
                GetWindowThreadProcessId(handle, out var pid);
                if (pid != Environment.ProcessId || !IsWindowVisible(handle))
                    return;
                var title = new StringBuilder(256);
                GetWindowText(handle, title, title.Capacity);
                var value = title.ToString().Trim();
                if (!value.Equals("SCH List", StringComparison.OrdinalIgnoreCase) && !value.Equals("PCB List", StringComparison.OrdinalIgnoreCase))
                    return;
                var target = GetAncestor(handle, 2);
                if (target == IntPtr.Zero)
                    target = handle;
                var targetClass = new StringBuilder(256);
                GetClassName(target, targetClass, targetClass.Capacity);
                if (targetClass.ToString().Equals("TDocumentForm", StringComparison.OrdinalIgnoreCase))
                    target = handle;
                if (ShowWindow(target, 0))
                    hiddenWindows.Add(target);
            }
            EnumWindows((handle, _) => { Inspect(handle); EnumChildWindows(handle, (child, __) => { Inspect(child); return true; }, IntPtr.Zero); return true; }, IntPtr.Zero);
            Pump(100);
        }
        public void Dispose()
        {
            if (gui is not null)
                foreach (var name in hidden)
                    try
                    {
                        gui.SetPanelVisibleInCurrentForm(name, true);
                    }
                    catch { }
            foreach (var handle in hiddenWindows)
                try
                {
                    if (IsWindow(handle))
                        ShowWindow(handle, 5);
                }
                catch { }
            Pump(120);
        }
    }
    private static PanelScope HideCapturePanels(IClient client)
    {
        var scope = new PanelScope(IClientHelper.GetGUIManager(client));
        scope.HideVisible();
        Pump(50);
        return scope;
    }
    private static void RequireFocusedDocument(IClient client, string path)
    {
        var current = WorkspaceActions.CurrentViewDocumentPath(client);
        if (string.IsNullOrWhiteSpace(current) || !string.Equals(Path.GetFullPath(current), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase))
            throw new ApiException(422, "DOCUMENT_FOCUS_MISMATCH", "Altium did not activate the requested render source.", new
            {
                requested_path = path,
                current_view_document = current
            });
    }

    private static byte[] Capture(Rectangle source, int width, int height)
    {
        using var profSpan = Prof.Span("image.capture_screen");
        FrozenScreenScope.ThawActive();   // a screen copy needs the window to repaint
        using var native = new Bitmap(source.Width, source.Height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(native))
            graphics.CopyFromScreen(source.Location, System.Drawing.Point.Empty, source.Size);
        using var bitmap = new Bitmap(width, height, PixelFormat.Format24bppRgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.Clear(Color.Black);
            var scale = Math.Min(width / (double)source.Width, height / (double)source.Height);
            var targetWidth = Math.Max(1, (int)Math.Round(source.Width * scale));
            var targetHeight = Math.Max(1, (int)Math.Round(source.Height * scale));
            var target = new Rectangle((width - targetWidth) / 2, (height - targetHeight) / 2, targetWidth, targetHeight);
            graphics.DrawImage(native, target);
        }
        using var stream = new MemoryStream();
        bitmap.Save(stream, ImageFormat.Png);
        return stream.ToArray();
    }
    private static void RunProcess(IClient client, string process, string parameters)
    {
        FrozenScreenScope.ThawActive();   // an Altium process may show a dialog: never with the screen frozen
        NativeProcessPolicy.Dispatch(client, process, ref parameters, IClientHelper.GetCurrentView(client));
    }
    private static void Pump(int milliseconds)
    {
        using var profSpan = Prof.Span("ui.pump");
        JobPhases.Count("pump.calls");
        JobPhases.Mark("pump.before");
        var until = Environment.TickCount64 + milliseconds;
        do
        {
            System.Windows.Forms.Application.DoEvents();
            Thread.Sleep(10);
        } while (Environment.TickCount64 < until);
        JobPhases.Mark("pump.actual");
    }
    private static string RequiredString(JsonElement value, string name) => value.TryGetProperty(name, out var item) && item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()) ? item.GetString()! : throw new ApiException(400, "FIELD_REQUIRED", name);
    private static string[] Strings(JsonElement value, string name) => JsonFields.Strings(value, name);
    private static int IntValue(JsonElement value, string name, int fallback, int min, int max)
    {
        var result = JsonFields.Int(value, name, fallback);
        if (result < min || result > max)
            throw new ApiException(400, "INVALID_INTEGER", name);
        return result;
    }
    private static bool BoolValue(JsonElement value, string name, bool fallback) => JsonFields.Bool(value, name, fallback);
    private static string CanonicalView(string value) => value.Trim().ToLowerInvariant() switch
    {
        "2d" => "2d",
        "top" => "top",
        "bottom" => "bottom",
        "front" => "front",
        "back" => "back",
        "left" => "left",
        "right" => "right",
        "isometric" or "iso" => "isometric",
        _ => throw new ApiException(400, "UNKNOWN_VIEW", value)
    };
    private static void RequireUnique(string[] values, string field)
    {
        if (values.Length != values.Distinct(StringComparer.OrdinalIgnoreCase).Count())
            throw new ApiException(400, "DUPLICATE_RENDER_TARGET", $"{field} contains duplicate values.");
    }
    private static string Slug(string value) => string.Concat(value.Select(character => char.IsLetterOrDigit(character) || "._-".Contains(character) ? character : '-')).Trim('-');
    private static string CaptureHash(object value) => ((CaptureResult)value).sha256;
    // An output still on the render write lane is hashed once it is on disk.
    private static string HashFile(string path) { RenderOutputWrites.WaitFor(path); return Etch.ProviderData.FileSha256.Hex(path); }
    private static string HashText(string value) => HashBytes(Encoding.UTF8.GetBytes(value)); private static string HashBytes(byte[] value) => Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    private delegate bool EnumWindowsProc(IntPtr handle, IntPtr value); [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr value); [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr value); [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out int processId); [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr handle); [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr handle); [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr handle, uint flags); [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr handle, int command); [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr handle); [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr handle, StringBuilder value, int count); [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr handle, StringBuilder value, int count); [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr handle, out NativeRect rect); [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr handle, ref NativePoint point); [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle); private struct NativeRect
    {
        public int Left, Top, Right, Bottom;
    }
    private struct NativePoint
    {
        public int X, Y;
    }
}
