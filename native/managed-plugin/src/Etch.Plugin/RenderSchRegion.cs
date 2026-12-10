using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using DXP;

namespace Etch.Plugin;

/// <summary>SchDoc region crop for <c>render.document</c> (<c>sch_region_mils</c>). The SDK has no
/// schematic zoom-to-rectangle, so the sheet is framed natively (Zoom_All, or Zoom_Selected when
/// <c>selected_unique_ids</c> is given), the sheet-to-client transform is read from
/// <c>SCH.ISCH_GraphicalViewZoomableInterface.SCHLocationToClient</c>, and the native-resolution
/// screen grab of the editor canvas is cropped to the region (no resize: 1 canvas px = 1 PNG px).
/// The coordinate unit of SCHLocationToClient is calibrated on the paper at Zoom_All; an
/// unverifiable transform is refused (never a silent guess). Every capture is position-proven: drawn pins and
/// body-rectangle edges mapped through the published affine must land on drawn pixels of the captured frame
/// with a unique peak over a window of offsets (SCH_REGION_MAPPING_UNVERIFIED otherwise, reason unverified or
/// ambiguous); the canvas host window, every window above it in Z-order and the window/monitor DPI are checked.</summary>
internal static partial class RenderActions
{
    internal sealed record SchRegionRequest(double[] Mils, string Key);
    private sealed record SchRegionCalibration(SCH.ISCH_GraphicalViewZoomableInterface View, string ViewSource, double ArgPerMil, string ArgUnit, double[] SheetMils, object Evidence);

    private const double MmPerMil = SchRegionMath.MmPerMil;

    /// <summary>Null when <c>sch_region_mils</c> is absent; every incompatibility is rejected before native work.</summary>
    private static SchRegionRequest? ReadSchRegion(JsonElement parameters, bool sch, string[] views, string[] layers)
    {
        if (!parameters.TryGetProperty("sch_region_mils", out var value) || value.ValueKind == JsonValueKind.Null)
            return null;
        if (!sch)
            throw new ApiException(400, "RENDER_FRAMING_DOCUMENT_UNSUPPORTED", "sch_region_mils applies to a SchDoc only; frame a PcbDoc with pcb_region_nm.");
        foreach (var other in new[] { "highlight", "pcb_region_nm", "camera", "resource_type", "resource_id", "resource_sha256" })
            if (parameters.TryGetProperty(other, out var item) && item.ValueKind != JsonValueKind.Null)
                throw new ApiException(400, "RENDER_FRAMING_CONFLICT", $"sch_region_mils cannot be combined with {other}.");
        if (views.Length != 1 || views[0] != "2d" || layers.Length > 0)
            throw new ApiException(400, "RENDER_FRAMING_VIEW_UNSUPPORTED", "sch_region_mils renders exactly one 2d view.", new { views, layers });
        if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() != 4)
            throw new ApiException(400, "RENDER_REGION_INVALID", "sch_region_mils must be [x1, y1, x2, y2] in sheet mils (+y up).");
        var raw = value.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out var mils) && double.IsFinite(mils) && Math.Abs(mils) <= 1_000_000 ? mils
            : throw new ApiException(400, "RENDER_REGION_INVALID", "sch_region_mils values must be finite numbers of mils (|value| <= 1e6).")).ToArray();
        double[] region = [Math.Min(raw[0], raw[2]), Math.Min(raw[1], raw[3]), Math.Max(raw[0], raw[2]), Math.Max(raw[1], raw[3])];
        if (region[2] - region[0] < 1 || region[3] - region[1] < 1)
            throw new ApiException(400, "RENDER_REGION_INVALID", "sch_region_mils needs a width and height of at least 1 mil.", new { sch_region_mils = region });
        return new SchRegionRequest(region, HashText(JsonSerializer.Serialize(region, JsonOptions.Default))[..12]);
    }

    private static SCH.ISCH_GraphicalViewZoomableInterface ResolveSchZoomable(IClient client, SCH.ISch_Document schematic, IServerDocument document, out string source)
    {
        object? currentView = null;
        try { currentView = IClientHelper.GetCurrentView(client); } catch (Exception error) { AutomationModule.WriteDiagnostic("sch-region-view", error.Message); }
        var tried = new List<string>();
        foreach (var (name, candidate) in new (string, object?)[] { ("IClient.GetCurrentView", currentView), ("ISch_Document", schematic), ("IServerDocument", document) })
        {
            if (candidate is SCH.ISCH_GraphicalViewZoomableInterface zoomable)
            {
                source = name;
                return zoomable;
            }
            tried.Add($"{name}: {candidate?.GetType().FullName ?? "null"}");
        }
        throw new ApiException(422, "SCH_REGION_MAPPING_UNAVAILABLE", "No native SCH view exposes ISCH_GraphicalViewZoomableInterface (SCHLocationToClient); the region crop is refused.", new { tried });
    }

    private static (int X, int Y)? TrySchClient(SCH.ISCH_GraphicalViewZoomableInterface view, double mils, double yMils, double argPerMil)
    {
        if (SchRegionMath.ToArg(mils, argPerMil) is not { } x || SchRegionMath.ToArg(yMils, argPerMil) is not { } y)
            return null;
        view.SCHLocationToClient(x, y, out var px, out var py);
        return (px, py);
    }

    /// <summary>SCHLocationToClient for sheet mils; an argument outside int32 is SCH_REGION_NOT_VISIBLE (never a raw OverflowException).</summary>
    private static (int X, int Y) SchClient(SCH.ISCH_GraphicalViewZoomableInterface view, double xMils, double yMils, double argPerMil)
        => TrySchClient(view, xMils, yMils, argPerMil) ?? throw new ApiException(422, "SCH_REGION_NOT_VISIBLE",
            "The sheet point is outside the native coordinate range (int32) at this unit; the region cannot be on the canvas.", new { x_mils = xMils, y_mils = yMils, arg_per_mil = argPerMil });

    private static string WindowClass(IntPtr handle)
    {
        var name = new StringBuilder(256);
        GetClassName(handle, name, name.Capacity);
        return name.ToString();
    }

    /// <summary>Screen origin of the client area that SCHLocationToClient refers to: always the client origin of the canvas HWND
    /// EditorBounds picked. The window under the canvas centre must be SchView or the AD26 document form (TDocumentForm) and be
    /// that canvas, or its parent with the same client origin (SchRegionMath.HostProblem); otherwise SCH_REGION_HOST_MISMATCH.</summary>
    private static (System.Drawing.Point Origin, string Host, IntPtr Handle) SchClientOrigin(EditorCanvas canvas)
    {
        var bounds = canvas.Rect;
        var handle = WindowFromPoint(new NativePoint { X = bounds.X + bounds.Width / 2, Y = bounds.Y + bounds.Height / 2 });
        GetWindowThreadProcessId(handle, out var pid);
        if (handle == IntPtr.Zero || pid != Environment.ProcessId)
            throw new ApiException(422, "SCH_REGION_MAPPING_UNAVAILABLE", "The schematic canvas centre is not covered by an Altium window; the region crop is refused.", new { pid });
        var name = WindowClass(handle);
        var parent = GetAncestor(canvas.Handle, 1);
        var canvasOrigin = ClientOrigin(canvas.Handle);
        var parentOrigin = parent == IntPtr.Zero ? canvasOrigin : ClientOrigin(parent);
        if (SchRegionMath.HostProblem(name, handle == canvas.Handle, parent != IntPtr.Zero && handle == parent, canvasOrigin, parentOrigin) is { } problem)
            throw new ApiException(422, "SCH_REGION_HOST_MISMATCH", "The client frame of SCHLocationToClient is unknown (" + problem + "); the region crop is refused.", new
            {
                host_class = name, canvas_class = canvas.Class, host_is_canvas = handle == canvas.Handle, host_is_canvas_parent = handle == parent,
                canvas_client_origin = new[] { canvasOrigin.X, canvasOrigin.Y }, parent_client_origin = new[] { parentOrigin.X, parentOrigin.Y }
            });
        return (canvasOrigin, name, canvas.Handle);
    }

    private static System.Drawing.Point ClientOrigin(IntPtr handle)
    {
        var point = new NativePoint();
        ClientToScreen(handle, ref point);
        return new System.Drawing.Point(point.X, point.Y);
    }

    private static string AwarenessName(int awareness) => awareness switch { 0 => "unaware", 1 => "system-aware", 2 => "per-monitor-aware", _ => "invalid" };

    /// <summary>DPI gate (SchRegionMath.DpiProblem): the canvas window's own DPI awareness (GetWindowDpiAwarenessContext) and DPI
    /// (GetDpiForWindow) against the effective DPI of its monitor (GetDpiForMonitor, read per-monitor aware because a
    /// system-aware caller would get the system DPI back), our thread's awareness, and the crop's monitor (MonitorFromRect) =
    /// the window's monitor. Host 2026-12-03: one 144 DPI monitor, system-aware window at 144 DPI -> allowed.</summary>
    private static object RequireSchDpi(IntPtr canvas, Rectangle cropScreen)
    {
        var windowDpi = (int)GetDpiForWindow(canvas);
        var windowAwareness = GetAwarenessFromDpiAwarenessContext(GetWindowDpiAwarenessContext(canvas));
        var threadAwareness = GetAwarenessFromDpiAwarenessContext(GetThreadDpiAwarenessContext());
        var monitor = MonitorFromWindow(canvas, 2);
        var rect = new NativeRect { Left = cropScreen.Left, Top = cropScreen.Top, Right = cropScreen.Right, Bottom = cropScreen.Bottom };
        var cropMonitor = MonitorFromRect(ref rect, 0);
        var previous = SetThreadDpiAwarenessContext(new IntPtr(-4));
        int result; uint monitorX, monitorY;
        try { result = GetDpiForMonitor(monitor, 0, out monitorX, out monitorY); }
        finally { if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous); }
        var monitorDpi = result == 0 ? (int)monitorX : -1;
        var systemDpi = (int)GetDpiForSystem();
        var evidence = new
        {
            dpi = windowDpi, monitor_effective_dpi = monitorDpi, scaling = Math.Round(windowDpi / 96.0, 4), window_dpi_awareness = AwarenessName(windowAwareness),
            thread_dpi_awareness = AwarenessName(threadAwareness), system_dpi = systemDpi, crop_on_window_monitor = cropMonitor != IntPtr.Zero && cropMonitor == monitor,
            virtualization = "none: window DPI = monitor effective DPI (or per-monitor aware), thread not unaware above 96 DPI, a system-aware thread only on a monitor at the system DPI; position_proof checks the frame"
        };
        var problem = monitorDpi < 0 ? $"GetDpiForMonitor failed (0x{result:X8})" : SchRegionMath.DpiProblem(windowDpi, monitorDpi, windowAwareness, threadAwareness, cropMonitor != IntPtr.Zero && cropMonitor == monitor, systemDpi);
        if (problem is not null)
            throw new ApiException(422, "SCH_REGION_DPI_UNSUPPORTED", "The schematic window's pixels cannot be mapped 1:1 (" + problem + "); the region crop is refused.", evidence);
        return evidence;
    }

    private static SchRegionMath.WindowInfo WindowInfoOf(IntPtr handle, string relation)
    {
        GetWindowRect(handle, out var r);
        var cloaked = DwmGetWindowAttribute(handle, 14, out var value, sizeof(int)) == 0 && value != 0;
        // Review U6b D5: a layered window at alpha 0 (LWA_ALPHA = 2) paints nothing; unreadable attributes stay covering.
        var transparent = (GetWindowLongW(handle, -20) & 0x00080000) != 0 && GetLayeredWindowAttributes(handle, out _, out var alpha, out var flags) && (flags & 2) != 0 && alpha == 0;
        return new(WindowClass(handle), Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom), IsWindowVisible(handle), cloaked, IsIconic(handle), relation, transparent,
            WindowTitleOf(handle), WindowOwnerOf(handle));
    }

    /// <summary>The window's title for a refusal, redacted when it names a document (SchRegionMath.SafeWindowTitle).</summary>
    private static string? WindowTitleOf(IntPtr handle)
    {
        var text = new StringBuilder(256);
        return GetWindowText(handle, text, text.Capacity) > 0 ? SchRegionMath.SafeWindowTitle(text.ToString()) : null;
    }

    /// <summary>"altium" for a window of this process, else the owning executable's name (no path), or "pid N" when unreadable.</summary>
    private static string WindowOwnerOf(IntPtr handle)
    {
        GetWindowThreadProcessId(handle, out var pid);
        if (pid == (uint)Environment.ProcessId)
            return "altium";
        try { using var process = System.Diagnostics.Process.GetProcessById((int)pid); return process.ProcessName + ".exe"; }
        catch { return "pid " + pid; }
    }

    /// <summary>Every window above the canvas in Z-order (preceding siblings of the canvas and of each ancestor up to the
    /// top level, i.e. floating toolbars, panels, dialogs and other applications; layered/transparent ones included) and every
    /// child of the canvas must stay clear of the crop's screen rectangle (SchRegionMath.Obscuring); otherwise their pixels
    /// would be captured as schematic. Refused with SCH_REGION_CANVAS_OBSCURED naming the window class.</summary>
    private static void RequireUnobscured(IntPtr canvas, Rectangle cropScreen)
    {
        var windows = new List<SchRegionMath.WindowInfo>();
        var desktop = GetDesktopWindow();
        for (var w = canvas; w != IntPtr.Zero && w != desktop; w = GetAncestor(w, 1))
        {
            var relation = w == canvas ? "above the canvas" : "above ancestor " + WindowClass(w);
            for (var s = GetWindow(w, 3); s != IntPtr.Zero && windows.Count < 20000; s = GetWindow(s, 3))
                windows.Add(WindowInfoOf(s, relation));
        }
        EnumChildWindows(canvas, (child, _) => { windows.Add(WindowInfoOf(child, "child of the canvas")); return windows.Count < 20000; }, IntPtr.Zero);
        var clients = new List<Rectangle>();
        for (var w = canvas; w != IntPtr.Zero && w != desktop; w = GetAncestor(w, 1))
            clients.Add(ClientScreenRect(w));
        var visible = SchRegionMath.VisibleArea(clients);
        int[] Px(Rectangle r) => [r.Left, r.Top, r.Right, r.Bottom];
        var outside = SchRegionMath.CropOutsideVisible(cropScreen, visible);
        var covering = SchRegionMath.Obscuring(windows, cropScreen, visible);
        if (outside is not null || covering.Length > 0)
            throw new ApiException(422, "SCH_REGION_CANVAS_OBSCURED", (outside is not null ? "The schematic crop is not fully on the canvas's visible client area (" + outside + ")" : $"A {covering[0].Class} window{(covering[0].Title is null ? "" : " '" + covering[0].Title + "'")} (owner {covering[0].Owner ?? "unknown"}, {covering[0].Relation}, screen px {covering[0].Screen.Left},{covering[0].Screen.Top},{covering[0].Screen.Right},{covering[0].Screen.Bottom}) covers part of the schematic crop {cropScreen.Left},{cropScreen.Top},{cropScreen.Right},{cropScreen.Bottom}" + (covering.Length > 1 ? $" (+{covering.Length - 1} more)" : ""))
                + "; the captured pixels would not be the schematic. Close or move it and retry.", new
            {
                crop_screen_px = Px(cropScreen), canvas_visible_client_px = Px(visible), windows_checked = windows.Count,
                covering = covering.Take(8).Select(w => new { window_class = w.Class, title = w.Title, owner = w.Owner, relation = w.Relation, screen_px = Px(w.Screen) }),
                monitor_px = Px(System.Windows.Forms.Screen.FromRectangle(cropScreen).Bounds), virtual_screen_px = Px(System.Windows.Forms.SystemInformation.VirtualScreen)
            });
    }

    private static Rectangle ClientScreenRect(IntPtr handle)
    {
        GetClientRect(handle, out var r);
        var origin = ClientOrigin(handle);
        return new Rectangle(origin.X + r.Left, origin.Y + r.Top, r.Right - r.Left, r.Bottom - r.Top);
    }

    /// <summary>At Zoom_All the paper is of canvas scale: find the SCHLocationToClient argument unit for which
    /// the paper spans 40-160 % of the canvas with +y up. Refused otherwise. (AD26 Zoom_All fits the drawn
    /// objects, not the paper - test machine 2026-12-03 test-board ADC sheet: A3 paper 125 % of the canvas, partly off-canvas - so
    /// this calibrates the unit only; the position is proven per capture against drawn primitives.)</summary>
    private static SchRegionCalibration CalibrateSchRegion(IClient client, SCH.ISch_Document schematic, IServerDocument document)
    {
        var view = ResolveSchZoomable(client, schematic, document, out var viewSource);
        ((SCHInterfaces.ISchDocument)(object)schematic).Zoom_All();
        Pump(150);
        if (!TryReadSchDocSheetSizeMm(schematic, null, out var widthMm, out var heightMm, out var style))
            throw new ApiException(422, "SCH_REGION_MAPPING_UNVERIFIED", "The sheet size is unreadable, so the SCHLocationToClient unit cannot be calibrated; the region crop is refused.");
        var sheetMils = new[] { widthMm / MmPerMil, heightMm / MmPerMil };
        var canvas = EditorCanvasOf(client, "schdoc");
        var bounds = canvas.Rect;
        var (origin, host, canvasHandle) = SchClientOrigin(canvas);
        var dpi = RequireSchDpi(canvasHandle, bounds);
        var trials = new List<object>();
        foreach (var (argPerMil, unit) in new[] { (10_000d, "TCoord (10000 per mil)"), (1d, "mil"), (0.1d, "DXP 10-mil unit") })
        {
            (int X, int Y)? q0, qw, qh;
            try
            {
                q0 = TrySchClient(view, 0, 0, argPerMil);
                qw = TrySchClient(view, sheetMils[0], 0, argPerMil);
                qh = TrySchClient(view, 0, sheetMils[1], argPerMil);
            }
            catch (Exception error) when (error is not ApiException)
            {
                trials.Add(new { unit, error = error.GetType().Name, message = error.Message });
                continue;
            }
            if (q0 is not { } p0 || qw is not { } pw || qh is not { } ph)
            {
                trials.Add(new { unit, error = "int32 overflow", message = "sheet extent does not fit SCHLocationToClient's int arguments at this unit" });
                continue;
            }
            var spanX = pw.X - p0.X;
            var spanY = p0.Y - ph.Y;
            var fit = Math.Max(spanX / (double)bounds.Width, spanY / (double)bounds.Height);
            var left = p0.X + origin.X - bounds.X; var top = ph.Y + origin.Y - bounds.Y;
            var inside = left >= -0.05 * bounds.Width && top >= -0.05 * bounds.Height && left + spanX <= 1.05 * bounds.Width && top + spanY <= 1.05 * bounds.Height;
            trials.Add(new { unit, paper_client_px = new[] { p0.X, ph.Y, pw.X, p0.Y }, fit_ratio = Math.Round(fit, 4), paper_in_canvas = inside });
            if (spanX > 0 && spanY > 0 && fit >= 0.4 && fit <= 1.6)
                return new SchRegionCalibration(view, viewSource, argPerMil, unit, sheetMils, new
                {
                    zoom = "Zoom_All",
                    sheet_style = style,
                    sheet_mils = sheetMils.Select(item => Math.Round(item, 3)),
                    paper_canvas_px = new[] { left, top, left + spanX, top + spanY },
                    fit_ratio = Math.Round(fit, 4),
                    paper_in_canvas = inside,
                    canvas = new { bounds.X, bounds.Y, bounds.Width, bounds.Height },
                    canvas_class = canvas.Class,
                    client_host = host,
                    client_origin = new { origin.X, origin.Y },
                    dpi
                });
        }
        throw new ApiException(422, "SCH_REGION_MAPPING_UNVERIFIED", "SCHLocationToClient did not map the paper onto the Zoom_All canvas under any known unit; the region crop is refused.", new
        {
            sheet_mils = sheetMils, canvas = new { bounds.X, bounds.Y, bounds.Width, bounds.Height }, client_host = host, client_origin = new { origin.X, origin.Y }, trials
        });
    }

    /// <summary>Drawn straight primitives with known sheet locations, nearest the region centre first: pin lines from the native
    /// Location + PinLength + Orientation (visible pins of the current part and display mode; checked against the pin's
    /// bounding box so a non-sheet-absolute location is skipped), body-rectangle edges, axis-aligned wire segments and
    /// sheet-symbol rectangle edges (Location = top-left, XSize right, YSize down; checked against its bounding box).</summary>
    private static List<SchRegionMath.Segment> SchProofSegments(SCH.ISch_Document schematic, double[] region)
    {
        var cx = (region[0] + region[2]) / 2; var cy = (region[1] + region[3]) / 2;
        var found = new List<SchRegionMath.Segment>();
        static double Mil(int coordinate) => NativeUnits.CoordToMils(coordinate);
        static bool Inside(SchRegionMath.Segment s, (double X1, double Y1, double X2, double Y2) box)
            => new[] { (s.X1, s.Y1), (s.X2, s.Y2) }.All(p => p.Item1 >= Math.Min(box.X1, box.X2) - 1 && p.Item1 <= Math.Max(box.X1, box.X2) + 1 && p.Item2 >= Math.Min(box.Y1, box.Y2) - 1 && p.Item2 <= Math.Max(box.Y1, box.Y2) + 1);
        static (double, double, double, double) Box(SCH.ISch_GraphicalObject graphical) { var r = SCH.ISch_GraphicalObjectHelper.BoundingRectangle(graphical); return (Mil(r.X1), Mil(r.Y1), Mil(r.X2), Mil(r.Y2)); }
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
        if (iterator is null)
            return [];
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                var objectId = value.Internal_GetState_ObjectId();
                try
                {
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eWire"))
                    {
                        var polygon = (SCH.ISch_Polygon)value;
                        var vertices = new List<(double X, double Y)>();
                        for (var index = 1; index <= polygon.GetState_VerticesCount(); index++)
                        {
                            var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index);
                            vertices.Add((Mil(vertex.X), Mil(vertex.Y)));
                        }
                        found.AddRange(SchRegionMath.WireSegments("wire", vertices));
                        continue;
                    }
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eSheetSymbol"))
                    {
                        var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)value);
                        var group = (SCH.ISch_RectangularGroup)value;
                        var (l, t) = (Mil(at.X), Mil(at.Y));
                        var edges = SchRegionMath.RectangleEdges("sheet-symbol", l, t - Mil(group.GetState_YSize()), l + Mil(group.GetState_XSize()), t);
                        var box = Box((SCH.ISch_GraphicalObject)value);
                        if (edges.All(edge => Inside(edge, box)))
                            found.AddRange(edges);
                        continue;
                    }
                }
                catch (Exception error) when (error is not ApiException) { continue; /* optional native read: skip the primitive, never guess */ }
                if (objectId != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                    continue;
                var component = (SCH.ISch_Component)value;
                var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "?";
                var part = component.GetState_CurrentPartID();
                int? mode = null;
                try { mode = Convert.ToInt32(component.GetState_DisplayMode()); } catch (Exception error) when (error is not ApiException) { }
                var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
                if (children is null)
                    continue;
                try
                {
                    for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                    {
                        try
                        {
                            var id = child.Internal_GetState_ObjectId();
                            if (id != (int)AltiumEnum.Value<SCH.TObjectId>("ePin") && id != (int)AltiumEnum.Value<SCH.TObjectId>("eRectangle"))
                                continue;
                            var graphical = (SCH.ISch_GraphicalObject)child;
                            if (graphical.GetState_OwnerPartId() is var owner && owner != 0 && owner != part)
                                continue;
                            if (mode is { } displayMode && Convert.ToInt32(graphical.GetState_OwnerPartDisplayMode()) != displayMode)
                                continue;
                            var box = Box(graphical);
                            if (id == (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                            {
                                var pin = (SCH.ISch_Pin)child;
                                if (pin.GetState_IsHidden())
                                    continue;
                                var at = SCH.ISch_GraphicalObjectHelper.GetState_Location(graphical);
                                if (SchRegionMath.PinLine($"{designator}.{pin.GetState_Designator()}", Mil(at.X), Mil(at.Y), Mil(pin.GetState_PinLength()), (int)pin.Internal_GetState_Orientation()) is { } line && Inside(line, box))
                                    found.Add(line);
                            }
                            else if (Math.Abs(box.Item3 - box.Item1) >= 50 && Math.Abs(box.Item4 - box.Item2) >= 50)
                                found.AddRange(SchRegionMath.RectangleEdges(designator + "/body", box.Item1, box.Item2, box.Item3, box.Item4));
                        }
                        catch (Exception error) when (error is not ApiException) { /* optional native read: skip the primitive, never guess */ }
                    }
                }
                finally { var owned = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        return found.OrderBy(s => Math.Abs((s.X1 + s.X2) / 2 - cx) + Math.Abs((s.Y1 + s.Y2) / 2 - cy)).ToList();
    }

    /// <summary>The document's sheet (paper) colour as 24-bit RGB; null when unreadable.</summary>
    private static int? SheetColour(SCH.ISch_Document schematic)
    {
        try { return (object)schematic is SCHInterfaces.IGraphicalObject sheet ? SchRegionMath.ColorRefToRgb(unchecked((uint)sheet.GetState_AreaColor())) : null; }
        catch (Exception error) when (error is not ApiException) { return null; }
    }

    private static int[] FramePixels(Bitmap bitmap)
    {
        var data = bitmap.LockBits(new Rectangle(0, 0, bitmap.Width, bitmap.Height), ImageLockMode.ReadOnly, PixelFormat.Format24bppRgb);
        try
        {
            var raw = new byte[data.Stride * bitmap.Height];
            Marshal.Copy(data.Scan0, raw, 0, raw.Length);
            var rgb = new int[bitmap.Width * bitmap.Height];
            for (var y = 0; y < bitmap.Height; y++)
                for (var x = 0; x < bitmap.Width; x++)
                {
                    var i = y * data.Stride + x * 3;
                    rgb[y * bitmap.Width + x] = (raw[i + 2] << 16) | (raw[i + 1] << 8) | raw[i];
                }
            return rgb;
        }
        finally { bitmap.UnlockBits(data); }
    }

    /// <summary>Crop the stable native canvas to the region; the PNG's pixel_mapping is the native
    /// sheet-to-client transform shifted to the crop origin, proven against drawn primitives in the frame.</summary>
    private static CaptureResult CaptureSchRegion(IClient client, SchRegionCalibration calibration, SCH.ISch_Document schematic, string source, string sourceHash, string output, string name, SchRegionRequest region, string zoom)
    {
        if (SchRegionMath.RegionSheetProblem(region.Mils, calibration.SheetMils[0], calibration.SheetMils[1]) is { } problem)
            throw new ApiException(422, "SCH_REGION_NOT_VISIBLE", "The requested region is not on the sheet: " + problem + ".", new { sch_region_mils = region.Mils, sheet_mils = calibration.SheetMils });
        var requested = region.Mils;
        // Clamp to the sheet BEFORE mapping: the crop and the proof see sheet pixels only; the request is reported alongside.
        region = region with { Mils = SchRegionMath.ClampToSheet(region.Mils, calibration.SheetMils[0], calibration.SheetMils[1]) };
        var path = Path.Combine(output, Slug(name) + "--sch-region-" + region.Key + (zoom == "Zoom_Selected" ? "-sel" : "") + ".png");
        if (zoom == "Zoom_All")
            zoom = ZoomCanvasToRegion(client, calibration, schematic, region);
        var k = calibration.ArgPerMil;
        string? previous = null;
        var frames = 0;
        for (var attempt = 0; attempt < 20; attempt++)
        {
            System.Windows.Forms.Application.DoEvents();
            if (attempt > 0)
                Thread.Sleep(4);
            var canvas = EditorCanvasOf(client, "schdoc");
            var bounds = canvas.Rect;
            var (origin, host, hostHandle) = SchClientOrigin(canvas);
            var dx = origin.X - bounds.X;
            var dy = origin.Y - bounds.Y;
            var p1 = SchClient(calibration.View, region.Mils[0], region.Mils[3], k);
            var p2 = SchClient(calibration.View, region.Mils[2], region.Mils[1], k);
            var (wanted, crop) = SchRegionMath.Crop(p1, p2, dx, dy, bounds.Width, bounds.Height);
            if (crop.Width < 8 || crop.Height < 8)
                throw new ApiException(422, "SCH_REGION_NOT_VISIBLE", "The requested sheet region is not on the native canvas at this zoom.", new
                {
                    zoom, sch_region_mils = region.Mils, region_canvas_px = new[] { wanted.Left, wanted.Top, wanted.Right, wanted.Bottom }, canvas = new { bounds.Width, bounds.Height }
                });
            var cropScreen = new Rectangle(bounds.X + crop.X, bounds.Y + crop.Y, crop.Width, crop.Height);
            var dpi = RequireSchDpi(hostHandle, cropScreen);
            RequireUnobscured(hostHandle, cropScreen);
            using var native = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format24bppRgb);
            using (var graphics = Graphics.FromImage(native))
                graphics.CopyFromScreen(bounds.Location, System.Drawing.Point.Empty, bounds.Size);
            using var cropped = native.Clone(crop, PixelFormat.Format24bppRgb);
            var bytes = EncodePng(cropped);
            frames++;
            var hash = HashBytes(bytes);
            var signature = $"{hash}|{crop}|{dx},{dy}|{p1}|{p2}";
            if (signature == previous)
            {
                var shift = SchRegionMath.PngShift(dx, dy, crop);
                var fit = FitSchAffine(calibration, region, shift.X, shift.Y);
                var frame = FramePixels(native);
                var (background, backgroundSource) = SchRegionMath.Background(frame, bounds.Width, bounds.Height, crop, SheetColour(schematic));
                var pxPerMil = Math.Sqrt(Math.Abs(fit.Affine.Det));
                // The proof maps through the PUBLISHED affine (PNG px) plus the crop origin into the full canvas frame.
                var proof = SchRegionMath.Prove(SchProofSegments(schematic, region.Mils), (x, y) => { var p = fit.Affine.Apply(x, y); return (p.X + crop.X, p.Y + crop.Y); },
                    frame, bounds.Width, bounds.Height, background, pxPerMil, scanWidth: crop.Width, scanHeight: crop.Height);
                var proofEvidence = new
                {
                    method = "pin lines (native Location+PinLength+Orientation), body-rectangle edges, axis-aligned wire segments and sheet-symbol edges mapped through mils_to_px + crop origin; at most 16 per axis (body/sheet-symbol edges first, then each column's two end segments, then nearest the centre); a segment matches when a drawn line (one colour, <= 12 px thick, a different colour on both perpendicular sides, continuous along) passes through all 5 probes; per axis the match count is scanned over every perpendicular shift across the whole crop extent (+-window_px = crop width-1 for x, height-1 for y): the peak within +-2 px must hold >= 75 % of the checkable segments and every shift > 2 px from that peak must score clearly lower (<= 50 % of the peak, or >= max(2, 15 %) fewer); 100 mil pitch < 8 px is refused",
                    background_rgb = $"#{background:X6}", background_source = backgroundSource,
                    passed = proof.Passed, reason = proof.Ambiguous ? "ambiguous" : proof.Passed ? "verified" : "unverified", detail = proof.Reason, pitch_px = proof.PitchPx,
                    checked_primitives = proof.Checked, verified_primitives = proof.Verified, axes_verified = proof.AxesVerified,
                    axes = proof.Axes.Select(a => new { axis = a.Axis, checked_primitives = a.Checked, peak = a.Peak, peak_offset_px = a.PeakOffsetPx, second_best = a.SecondBest, second_best_offset_px = a.SecondBestOffsetPx, window_px = a.WindowPx, verdict = a.Verdict }),
                    primitives = proof.Segments.Take(12).Select(s => new { source = s.Source, axis = s.Axis, verified = s.Verified, frame_px = s.ProbesPx })
                };
                if (!proof.Passed)
                    throw new ApiException(422, "SCH_REGION_MAPPING_UNVERIFIED", (proof.Ambiguous ? "The position proof is ambiguous (" : "The sheet-to-pixel mapping did not land on drawn lines in the captured frame (") + proof.Reason + "); the region crop is refused.", new { reason = proof.Ambiguous ? "ambiguous" : "unverified", position_proof = proofEvidence, client_host = host, crop_canvas_px = new[] { crop.Left, crop.Top, crop.Right, crop.Bottom } });
                // Honest accuracy: the best drawn-line alignment's distance from the published offset plus 1 px quantisation, or the affine residual.
                var accuracy = Math.Max(1 + proof.Axes.Max(a => Math.Abs(a.PeakOffsetPx)), (int)Math.Ceiling(fit.Residual));
                File.WriteAllBytes(path, bytes);
                var mapping = SchAffineMapping(calibration, region, requested, fit, crop, wanted, host, zoom, proofEvidence, dpi, accuracy);
                return new CaptureResult(name, 0, "2d", null, path, hash, "disabled", true, 2, frames, crop.Width, crop.Height,
                    new { bounds.X, bounds.Y, bounds.Width, bounds.Height }, null, "native editor canvas crop (no resize)", null, mapping);
            }
            previous = signature;
        }
        throw new ApiException(422, "RENDER_DID_NOT_STABILIZE", $"{name} sch region did not produce two identical native frames.");
    }

    /// <summary>On a large sheet Zoom_All draws a 100 mil pitch in a few pixels, too small for the position proof. Zoom the
    /// canvas onto the region (plus a 10 % margin) with Altium's documented Sch:Zoom process (Action=Area, two sheet corners),
    /// then check through SCHLocationToClient that the region is now larger and wholly on the canvas. Otherwise Zoom_All is
    /// restored and the crop proceeds as before (the proof still decides). The sheet is not changed.</summary>
    private static string ZoomCanvasToRegion(IClient client, SchRegionCalibration calibration, SCH.ISch_Document schematic, SchRegionRequest region)
    {
        var k = calibration.ArgPerMil;
        var canvas = EditorCanvasOf(client, "schdoc").Rect;
        (int Width, int Height) Span() { var a = SchClient(calibration.View, region.Mils[0], region.Mils[3], k); var b = SchClient(calibration.View, region.Mils[2], region.Mils[1], k); return (Math.Abs(b.X - a.X), Math.Abs(b.Y - a.Y)); }
        bool OnCanvas() { var a = SchClient(calibration.View, region.Mils[0], region.Mils[3], k); var b = SchClient(calibration.View, region.Mils[2], region.Mils[1], k); return Math.Min(a.X, b.X) >= 0 && Math.Min(a.Y, b.Y) >= 0 && Math.Max(a.X, b.X) <= canvas.Width && Math.Max(a.Y, b.Y) <= canvas.Height; }
        var before = Span();
        if (before.Width >= canvas.Width * 0.5 || before.Height >= canvas.Height * 0.5)
            return "Zoom_All";
        var marginX = (region.Mils[2] - region.Mils[0]) * 0.1;
        var marginY = (region.Mils[3] - region.Mils[1]) * 0.1;
        string Arg(double mils) => (SchRegionMath.ToArg(mils, k) ?? throw new ApiException(422, "SCH_REGION_NOT_VISIBLE", "The region corner is outside the native coordinate range.", new { mils })).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var parameters = "Action=Area|Location1.X=" + Arg(region.Mils[0] - marginX) + "|Location1.Y=" + Arg(region.Mils[1] - marginY)
            + "|Location2.X=" + Arg(region.Mils[2] + marginX) + "|Location2.Y=" + Arg(region.Mils[3] + marginY);
        try
        {
            NativeProcessPolicy.Dispatch(client, "Sch:Zoom", ref parameters, IClientHelper.GetCurrentView(client));
            for (var pump = 0; pump < 5; pump++) { System.Windows.Forms.Application.DoEvents(); Thread.Sleep(20); }
            var after = Span();
            if (after.Width > before.Width * 1.5 && OnCanvas())
                return "Zoom_Region";
        }
        catch (Exception error) when (error is not ApiException) { /* a build without Action=Area: fall back to Zoom_All below */ }
        ((SCHInterfaces.ISchDocument)(object)schematic).Zoom_All();
        System.Windows.Forms.Application.DoEvents();
        return "Zoom_All";
    }

    private sealed record SchFit(RenderLayerResolver.Affine Affine, double Residual, double Span);

    private static SchFit FitSchAffine(SchRegionCalibration calibration, SchRegionRequest region, int shiftX, int shiftY)
    {
        var k = calibration.ArgPerMil;
        var cx = SchRegionMath.Snap((region.Mils[0] + region.Mils[2]) / 2, k);
        var cy = SchRegionMath.Snap((region.Mils[1] + region.Mils[3]) / 2, k);
        (int X, int Y) Png(double xMils, double yMils) { var p = SchClient(calibration.View, xMils, yMils, k); return (p.X + shiftX, p.Y + shiftY); }
        var o = Png(cx, cy);
        // Integer client pixels: fit over ~20000 px so quantisation is <= 1e-4 px/px (as the PCB affine); the span is
        // capped so no probe argument leaves int32 (SchRegionMath.FitSpan).
        var rough = Math.Abs(Png(cx + 1000, cy).X - o.X) / 1000.0;
        var span = SchRegionMath.FitSpan(cx, cy, rough, k) is { } fitSpan ? SchRegionMath.SnapDown(fitSpan, k) : throw new ApiException(422, "SCH_REGION_NOT_VISIBLE", "The region centre is too far from the sheet origin for a safe int32 affine fit.", new { centre_mils = new[] { cx, cy } });
        var fit = RenderLayerResolver.Affine.FromProbes(o, Png(cx + span, cy), Png(cx, cy + span), cx, cy, span);
        if (Math.Abs(fit.Det) < 1e-12)
            throw new ApiException(422, "PIXEL_MAPPING_DEGENERATE", "The native schematic view transform is singular.", new { a = fit.A, b = fit.B, c = fit.C, d = fit.D });
        var (checkX, checkY) = (SchRegionMath.Snap(cx - span / 2, k), SchRegionMath.Snap(cy + span / 3, k));
        var check = Png(checkX, checkY);
        var predicted = fit.Apply(checkX, checkY);
        var residual = Math.Max(Math.Abs(predicted.X - check.X), Math.Abs(predicted.Y - check.Y));
        if (residual > 2.5)
            throw new ApiException(422, "PIXEL_MAPPING_NOT_AFFINE", "The native schematic view transform failed the affine check.", new { residual_px = residual });
        return new(fit, residual, span);
    }

    private static object SchAffineMapping(SchRegionCalibration calibration, SchRegionRequest region, double[] requested, SchFit sch, Rectangle crop, Rectangle wanted, string host, string zoom, object proof, object dpi, int accuracy)
    {
        var fit = sch.Affine;
        var inverse = fit.Inverse();
        var mm = SchRegionMath.MilsToMm(fit);
        var mmInverse = mm.Inverse();
        static double R(double value) => Math.Round(value, 9);
        static double[][] M(RenderLayerResolver.Affine a) => [[R(a.A), R(a.B), R(a.Tx)], [R(a.C), R(a.D), R(a.Ty)]];
        return new
        {
            mode = "native-sch-affine",
            framing = zoom + " + crop",
            coordinate_api = "SCH.ISCH_GraphicalViewZoomableInterface.SCHLocationToClient (" + calibration.ViewSource + ")",
            coordinate_argument_unit = calibration.ArgUnit,
            sheet_frame = "sheet coordinates (sch.query bounds_mm, sch_region_mils); origin bottom-left of the sheet; +y up",
            pixel_frame = "this PNG's pixels, origin top-left, +y down (a native-resolution crop of the editor canvas, not resized)",
            capture_size_px = new { width = crop.Width, height = crop.Height },
            mils_to_px = M(fit),
            px_to_mils = M(inverse),
            mm_to_px = M(mm),
            px_to_mm = M(mmInverse),
            px_per_mil = R(Math.Sqrt(Math.Abs(fit.Det))),
            px_per_mm = R(Math.Sqrt(Math.Abs(mm.Det))),
            region_mils = region.Mils,
            region_mils_requested = requested,
            region_clamped_to_sheet = !requested.SequenceEqual(region.Mils),
            region_mm = region.Mils.Select(value => R(value * MmPerMil)),
            crop_canvas_px = new[] { crop.Left, crop.Top, crop.Right, crop.Bottom },
            clamped_to_canvas = crop != wanted,
            client_host = host,
            dpi,
            calibration = calibration.Evidence,
            position_proof = proof,
            accuracy_px = accuracy,
            accuracy = "+-accuracy_px: 1 px quantisation (SCHLocationToClient returns whole client pixels) plus the offset of the best drawn-line alignment from the published offset (position_proof.axes peak_offset_px), at least the affine check residual; fit probes are snapped to the argument unit so its rounding cannot hide a translation",
            check_residual_px = Math.Round(sch.Residual, 3),
            fit_span_mils = sch.Span,
            usage = "px = mils_to_px[0][0]*x_mils + mils_to_px[0][1]*y_mils + mils_to_px[0][2]; py likewise with row 1 (mm_to_px for millimetres)"
        };
    }

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(NativePoint point);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr handle);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr handle, int index);
    [DllImport("user32.dll")] private static extern bool GetLayeredWindowAttributes(IntPtr handle, out uint colorKey, out byte alpha, out uint flags);
    [DllImport("user32.dll")] private static extern IntPtr GetThreadDpiAwarenessContext();
    [DllImport("user32.dll")] private static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDpiAwarenessContext(IntPtr handle);
    [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromRect(ref NativeRect rect, uint flags);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr handle, uint command);
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr handle, out NativeRect rect);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr handle);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr handle, int attribute, out int value, int size);

    internal static string SchVectorBackend => SchSvgBackend + " (native scene, viewBox crop)";

    /// <summary>Primary SchDoc region path: the native vector scene (Export_ToSvg) cropped by viewBox to the region. No canvas,
    /// zoom, window, Active Bar or DPI dependence. The scene affine (sheet rectangle + native sheet size) is checked on
    /// drawn pin hot ends and wire vertices (by UniqueId) before the crop is published. Returns null with a reason when
    /// the export produces no SVG or the check fails; the caller then falls back to the canvas crop.</summary>
    private static CaptureResult? TrySchRegionVector(SCH.ISch_Document schematic, string output, string name, SchRegionRequest region, out string? failure)
    {
        failure = null;
        var raw = Path.Combine(output, Slug(name) + "--sch-region-" + region.Key + ".native.svg");
        string text;
        try
        {
            if (!TrySchDocNativeSvg(schematic, raw, stamp: false))
            {
                failure = "export: vector export produced no SVG";
                return null;
            }
            text = File.ReadAllText(raw);
        }
        finally
        {
            try { if (File.Exists(raw)) File.Delete(raw); } catch (IOException) { }
        }
        if (!TryExtractSheetRect(text, out var sx, out var sy, out var sw, out var sh, out var landscape))
        {
            failure = "scene: no sheet rectangle in the native SVG";
            return null;
        }
        if (SchRegionMath.SvgTransformProblem(text) is { } transformed)
        {
            failure = "scene: " + transformed;
            return null;
        }
        // Sheet size: native GetState_SheetSizeX/Y (custom: CustomX/Y); the style table only when unreadable. (Host 2026-12-03
        // test-board ADC sheet: Altium's style "A3" is 15500 x 11100 mil, not ISO 420 x 297 mm.)
        var candidates = new List<(string Source, double W, double H)>();
        string style = "?";
        if (TryReadSchDocSheetSizeMm(schematic, landscape, out var widthMm, out var heightMm, out var styleName, out var sizeSource))
        {
            style = styleName;
            candidates.Add((sizeSource, widthMm / MmPerMil, heightMm / MmPerMil));
        }
        var trials = new List<string>();
        SchRegionMath.SvgSheet sheet = default;
        SchRegionMath.SvgCheck? check = null;
        double[] sheetMils = [], mils = [];
        var requested = region.Mils;
        var sheetSource = "";
        var drawn = SchRegionMath.SvgGroupEndpoints(text);
        foreach (var (source, w, h) in candidates)
        {
            if (SchRegionMath.SvgSheetScale(sx, sy, sw, sh, w, h, out var problem) is not { } candidate)
            {
                trials.Add($"{source} {w:0.#}x{h:0.#} mil: {problem}");
                continue;
            }
            if (SchRegionMath.RegionSheetProblem(region.Mils, w, h) is { } offSheet)
                throw new ApiException(422, "SCH_REGION_NOT_VISIBLE", "The requested region is not on the sheet: " + offSheet + ".", new { sch_region_mils = region.Mils, sheet_mils = new[] { w, h }, sheet_size_source = source });
            var clamped = SchRegionMath.ClampToSheet(region.Mils, w, h);
            var natives = SchVectorCheckPoints(schematic, clamped, out var scan);
            var result = SchRegionMath.CheckSvgMapping(candidate, natives, drawn);
            if (result.Passed)
            {
                (sheet, check, sheetMils, mils, sheetSource) = (candidate, result, [w, h], clamped, source);
                break;
            }
            trials.Add($"{source} {w:0.#}x{h:0.#} mil: mapping check {result.Matched}/{result.Checked}, {result.ByUniqueId} in own group (native points: {scan}; drawn: {drawn.Count} uid groups, {drawn.Values.Sum(v => v.Count)} line endpoints)"
                + (result.Misses.Length > 0 ? " first miss: " + result.Misses[0] : ""));
        }
        if (check is null)
        {
            failure = "scene: " + (trials.Count == 0 ? "no native sheet size readable" : string.Join("; ", trials));
            return null;
        }
        object Check() => new
        {
            method = "pin hot ends (native Location) and wire vertices of objects in the region, nearest the centre first (<= 32 objects), mapped through mils_to_svg, must each coincide with a line endpoint drawn in the same object's SVG group (group id = UniqueId; else any drawn line endpoint) within tolerance; >= 4 points, all matched, >= 4 of them in their own group",
            passed = check.Passed, checked_points = check.Checked, matched_points = check.Matched, checked_against_own_group = check.ByUniqueId, checked_against_any_endpoint = check.ByAnyEndpoint, worst_mils = check.WorstMils, tolerance_mils = 0.5,
            sheet_size_source = sheetSource, rejected_sheet_sizes = trials, sources = check.Sources, misses = check.Misses
        };
        var viewBox = SchRegionMath.SvgViewBox(sheet, mils);
        var regionWidthMm = Math.Abs(mils[2] - mils[0]) * MmPerMil;
        var regionHeightMm = Math.Abs(mils[3] - mils[1]) * MmPerMil;
        var path = Path.Combine(output, Slug(name) + "--sch-region-" + region.Key + ".svg");
        var bytes = Encoding.UTF8.GetBytes(SchRegionMath.CropSvgRoot(text, viewBox, regionWidthMm, regionHeightMm));
        File.WriteAllBytes(path, bytes);
        static double R(double value) => Math.Round(value, 9);
        var mapping = new
        {
            kind = "sch_region_vector",
            backend = SchVectorBackend,
            window_independent = true,
            coordinate_space = "SVG user units = native Export_ToSvg scene units; the crop is the root viewBox (preserveAspectRatio none)",
            sheet_style = style,
            sheet_mils = sheetMils.Select(R),
            scene_sheet_rect = new[] { sx, sy, sw, sh },
            scene_units_per_mil = R(sheet.K),
            mils_to_svg = new[] { new[] { R(sheet.K), 0, R(sheet.X) }, new[] { 0, R(-sheet.K), R(sheet.Y + sheet.H) } },
            view_box = viewBox.Select(R),
            region_mils = mils.Select(R),
            requested_region_mils = requested.Select(R),
            region_mm = mils.Select(value => R(value * MmPerMil)),
            width_mm = R(regionWidthMm),
            height_mm = R(regionHeightMm),
            raster = "a raster of width W px maps svg (u, v) to px ((u - view_box[0]) * W / view_box[2], (v - view_box[1]) * W / view_box[2])",
            mapping_check = Check()
        };
        return new CaptureResult(name, 0, "2d", null, path, HashBytes(bytes), "disabled", true, null, null, null, null, null, null, SchVectorBackend, null, mapping);
    }

    /// <summary>Native points for the vector mapping check: pin hot ends (Location) of components and wire vertices, with the
    /// UniqueId key of their SVG group; objects with a point inside the region, nearest the centre first, at most 32.</summary>
    private static List<(string Key, string Source, (double X, double Y)[] Points)> SchVectorCheckPoints(SCH.ISch_Document schematic, double[] region, out string scan)
    {
        int scanned = 0, wires = 0, pins = 0, undrawn = 0, failed = 0;
        string? firstError = null;
        static double Mil(int coordinate) => NativeUnits.CoordToMils(coordinate);
        var (x1, x2) = (Math.Min(region[0], region[2]), Math.Max(region[0], region[2]));
        var (y1, y2) = (Math.Min(region[1], region[3]), Math.Max(region[1], region[3]));
        var (cx, cy) = ((x1 + x2) / 2, (y1 + y2) / 2);
        bool Inside((double X, double Y) p) => p.X >= x1 && p.X <= x2 && p.Y >= y1 && p.Y <= y2;
        var found = new List<(string Key, string Source, (double X, double Y)[] Points)>();
        static string Uid(SCH.ISch_BasicContainer value) { try { return value.GetState_UniqueId() ?? ""; } catch (Exception error) when (error is not ApiException) { return ""; } }
        void Add(string kind, string uid, string source, (double X, double Y)[] points)
        {
            if (points.Length > 0 && points.Any(Inside))
                found.Add((uid, source, points));
        }
        var iterator = SCH.ISch_BasicContainerHelper.SchIterator_Create(schematic);
        if (iterator is null)
        {
            scan = "SchIterator_Create returned null";
            return found;
        }
        try
        {
            for (var value = SCH.ISch_IteratorHelper.FirstSchObject(iterator); value is not null; value = SCH.ISch_IteratorHelper.NextSchObject(iterator))
            {
                scanned++;
                try
                {
                    var objectId = value.Internal_GetState_ObjectId();
                    if (objectId == (int)AltiumEnum.Value<SCH.TObjectId>("eWire"))
                    {
                        var polygon = (SCH.ISch_Polygon)value;
                        var vertices = new List<(double X, double Y)>();
                        for (var index = 1; index <= polygon.GetState_VerticesCount(); index++)
                        {
                            var vertex = SCH.ISch_PolygonHelper.GetState_Vertex(polygon, index);
                            vertices.Add((Mil(vertex.X), Mil(vertex.Y)));
                        }
                        var wireId = Uid(value);
                        wires++;
                        Add("Wire", wireId, "wire " + wireId, vertices.ToArray());
                        continue;
                    }
                    if (objectId != (int)AltiumEnum.Value<SCH.TObjectId>("eSchComponent"))
                        continue;
                    var component = (SCH.ISch_Component)value;
                    var designator = SCH.ISch_ComponentHelper.GetState_SchDesignator(component)?.GetState_Text() ?? "?";
                    var (currentPart, currentMode) = (component.GetState_CurrentPartID(), (int)component.GetState_DisplayMode());
                    var children = SCH.ISch_BasicContainerHelper.SchIterator_Create(component);
                    if (children is null)
                        continue;
                    try
                    {
                        for (var child = SCH.ISch_IteratorHelper.FirstSchObject(children); child is not null; child = SCH.ISch_IteratorHelper.NextSchObject(children))
                        {
                            if (child.Internal_GetState_ObjectId() != (int)AltiumEnum.Value<SCH.TObjectId>("ePin"))
                                continue;
                            var pin = (SCH.ISch_Pin)child;
                            // Review U6c F4: hidden pins and pins of other parts / display modes are not drawn (no SVG group).
                            if (!SchRegionMath.PinDrawn(pin.GetState_IsHidden(), pin.GetState_OwnerPartId(), currentPart, (int)pin.GetState_OwnerPartDisplayMode(), currentMode))
                            {
                                undrawn++;
                                continue;
                            }
                            var at = SCH.ISch_GraphicalObjectHelper.GetState_Location((SCH.ISch_GraphicalObject)child);
                            pins++;
                            Add("Pin", Uid(child), $"pin {designator}.{pin.GetState_Designator()}", [(Mil(at.X), Mil(at.Y))]);
                        }
                    }
                    finally { var owned = children; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(component, ref owned); }
                }
                catch (Exception error) when (error is not ApiException)
                {
                    failed++;
                    firstError ??= error.GetType().Name + ": " + error.Message;
                    continue; /* optional native read: skip, never guess; counted and reported */
                }
            }
        }
        finally { var owned = iterator; SCH.ISch_BasicContainerHelper.SchIterator_Destroy(schematic, ref owned); }
        scan = $"{scanned} objects scanned, {wires} wires, {pins} pins read, {undrawn} undrawn pins skipped, {found.Count} in region, {failed} read errors" + (firstError is null ? "" : " (first: " + firstError + ")");
        return found.OrderBy(item => item.Points.Min(p => Math.Abs(p.X - cx) + Math.Abs(p.Y - cy))).Take(32).ToList();
    }
}
