namespace Etch.Plugin;

/// <summary>Board-stack layer resolution for single-layer PcbDoc renders (inner signal and plane
/// layers by their stack name, Mid-Layer n / Internal Plane n, or copper position L1..Ln) and the
/// native mm-to-pixel affine (+-1 px) of a 2d PCB capture.</summary>
internal static partial class RenderActions
{
    internal sealed record ResolvedPcbLayer(string Name, PCB.TV6_Layer V6, string Match, int? CopperIndex);

    /// <summary>The fixed display-layer names (CanonicalLayer) without throwing; null otherwise.</summary>
    private static string? FixedLayerName(string layer) => RenderLayerResolver.FixedName(layer);

    private static bool IsCopperV6(int id) => (id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_TopLayer") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_BottomLayer"))
        || (id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"));

    /// <summary>Copper (signal + plane) layers of the board's stack, top to bottom, with their names.</summary>
    private static (string Name, PCB.TV6_Layer V6)[] StackCopperLayers(PCB.IPCB_Board board)
    {
        var stack = PCB.IPCB_BoardHelper.GetState_LayerStack_V7(board) ?? throw new ApiException(422, "PCB_LAYER_STACK_UNAVAILABLE", "PCB layer stack is unavailable.");
        var rows = new List<(string, PCB.TV6_Layer)>();
        for (var layer = PCB.IPCB_LayerStack_V7Helper.FirstLayer(stack); layer is not null; layer = PCB.IPCB_LayerStack_V7Helper.NextLayer(stack, layer))
        {
            var id = (int)PCB.IPCB_LayerObject_V7Helper.LayerId(layer);
            if (IsCopperV6(id))
                rows.Add(((layer as PCB.IPCB_LayerObject)?.GetState_LayerName() ?? ((PCB.TV6_Layer)id).ToString(), (PCB.TV6_Layer)id));
        }
        return [.. rows];
    }

    /// <summary>The board stack's copper layers as pure resolver rows (V6 id, name, L-position, kind, generic n).</summary>
    private static RenderLayerResolver.StackRow[] StackCopperRows(PCB.IPCB_Board board) => StackCopperLayers(board).Select((row, at) =>
    {
        var id = (int)row.V6;
        var plane = (id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane16"));
        int? generic = plane ? id - (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_InternalPlane1") + 1
            : (id >= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1") && id <= (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer30")) ? id - (int)AltiumEnum.Value<PCB.TV6_Layer>("eV6_MidLayer1") + 1 : null;
        return new RenderLayerResolver.StackRow(id, row.Name, at + 1, plane ? "plane" : "signal", generic);
    }).ToArray();

    /// <summary>Resolve every requested layer once, up front, against the open board
    /// (RenderLayerResolver: fixed display name, stack name, Mid-Layer n / Internal Plane n, L&lt;n&gt;;
    /// rules that disagree fail AMBIGUOUS_LAYER). The returned objects are what CapturePcbLayer captures.</summary>
    private static ResolvedPcbLayer[] ResolveRequestedLayers(PCB.IPCB_Board board, string[] layers)
    {
        var copper = StackCopperRows(board);
        var result = RenderLayerResolver.ResolveAll(layers, copper, value => FixedLayerName(value) is { } name ? new RenderLayerResolver.Candidate((int)V6Layer(name), name, "fixed-name", null) : null);
        object Row(RenderLayerResolver.Candidate row) => new { name = row.Name, v6 = ((PCB.TV6_Layer)row.LayerId).ToString(), match = row.Match, copper_position = row.Position is { } n ? $"L{n}" : null };
        switch (result.Error)
        {
            case null:
                return result.Layers.Select(row => new ResolvedPcbLayer(row.Name, (PCB.TV6_Layer)row.LayerId, row.Match, row.Position)).ToArray();
            case "UNKNOWN_LAYER":
                throw new ApiException(400, "UNKNOWN_LAYER", result.Requested!, new
                {
                    requested = result.Requested,
                    stack_copper_layers = copper.Select(row => new { position = $"L{row.Position}", name = row.Name, v6 = ((PCB.TV6_Layer)row.LayerId).ToString() }).ToArray(),
                    fixed_layers = FixedLayerNames
                });
            case "DUPLICATE_LAYER":
                throw new ApiException(400, "DUPLICATE_LAYER", $"Two requested names resolve to {result.Candidates[0].Name}.", new { requested = layers, layer = result.Candidates[0].Name, candidates = result.Candidates.Select(Row).ToArray() });
            default:
                throw new ApiException(400, result.Error, $"{result.Requested} names more than one layer; use the stack name or L<n> that is unique.", new { requested = result.Requested, candidates = result.Candidates.Select(Row).ToArray() });
        }
    }

    private static object[]? LayerReport(ResolvedPcbLayer[]? layers) => layers?.Select(row => (object)new { name = row.Name, v6 = row.V6.ToString(), match = row.Match, copper_position = row.CopperIndex is { } n ? $"L{n}" : null }).ToArray();

    private static readonly string[] FixedLayerNames = ["Top Layer", "Bottom Layer", "Multi-Layer", "Top Overlay", "Bottom Overlay", "Top Paste", "Bottom Paste", "Top Solder", "Bottom Solder", "Mechanical 9", "Mechanical 11", "Mechanical 13", "Mechanical 15", "Mechanical 16"];

    /// <summary>The affine (+-1 px, whole client pixels) between board coordinates (absolute, the frame of pcb.query
    /// bounds_mm and pcb_region_nm) and capture pixels of the current exact-size 2d viewport, from
    /// IPCB_GraphicalView.PCBLocationToClient at three points ~20000 px apart (integer client pixels),
    /// verified at a fourth point (whole-pixel quantisation, residual &lt;= 2.5 px). Null in 3D.</summary>
    private static object? PcbAffineMapping(PCB.IPCB_GraphicalView graphical, int width, int height, long[]? regionNm, string framing)
    {
        if (graphical.Is3D())
            return null;
        var pose = ReadCameraPose(graphical, "2d");
        var cx = (int)Math.Round(pose.LookX);
        var cy = (int)Math.Round(pose.LookY);
        (int X, int Y) Client(int x, int y) { graphical.PCBLocationToClient(x, y, out var px, out var py); return (px, py); }
        var o = Client(cx, cy);
        // Integer client pixels: fit over a span of ~20000 px (10-1000 mm) so quantisation is <= 1e-4 px/px.
        var probe = Client(cx + NativeUnits.NanometersToCoord(10_000_000), cy);
        var roughPxPerMm = Math.Max(0.01, Math.Abs(probe.X - o.X) / 10.0);
        var spanMm = Math.Round(Math.Clamp(20000.0 / roughPxPerMm, 10.0, 1000.0));
        var span = NativeUnits.NanometersToCoord((long)(spanMm * 1_000_000));
        var ex = Client(cx + span, cy);
        var ey = Client(cx, cy + span);
        var cxMm = NativeUnits.CoordToMillimeters(cx); var cyMm = NativeUnits.CoordToMillimeters(cy);
        var fit = RenderLayerResolver.Affine.FromProbes(o, ex, ey, cxMm, cyMm, spanMm);
        if (Math.Abs(fit.Det) < 1e-9)
            throw new ApiException(422, "PIXEL_MAPPING_DEGENERATE", "The native 2d view transform is singular.", new { a = fit.A, b = fit.B, c = fit.C, d = fit.D });
        var inverse = fit.Inverse();
        // Verification point off both axes; residual in pixels of the fitted affine vs native.
        var vx = cx - span / 2; var vy = cy + span / 3;
        var v = Client(vx, vy);
        var vxMm = NativeUnits.CoordToMillimeters(vx); var vyMm = NativeUnits.CoordToMillimeters(vy);
        var predicted = fit.Apply(vxMm, vyMm);
        var residual = Math.Max(Math.Abs(predicted.X - v.X), Math.Abs(predicted.Y - v.Y));
        // Each PCBLocationToClient readback is rounded to whole pixels: 3 fit points + 1 check point bound
        // the honest residual near 1.5 px (host 2026-12-03: 1.5 at 16 and 78 px/mm); beyond 2.5 px it is not affine.
        if (residual > 2.5)
            throw new ApiException(422, "PIXEL_MAPPING_NOT_AFFINE", "The native 2d view transform failed the affine check.", new { residual_px = residual });
        object? regionPx = null;
        if (regionNm is { Length: 4 })
        {
            var p1 = Client(NativeUnits.NanometersToCoord(regionNm[0]), NativeUnits.NanometersToCoord(regionNm[1]));
            var p2 = Client(NativeUnits.NanometersToCoord(regionNm[2]), NativeUnits.NanometersToCoord(regionNm[3]));
            regionPx = new[] { Math.Min(p1.X, p2.X), Math.Min(p1.Y, p2.Y), Math.Max(p1.X, p2.X), Math.Max(p1.Y, p2.Y) };
        }
        static double R(double value) => Math.Round(value, 9);
        return new
        {
            mode = "native-2d-affine",
            framing,
            coordinate_api = "IPCB_GraphicalView.PCBLocationToClient",
            board_frame = "absolute board coordinates in mm (pcb.query bounds_mm, pcb_region_nm / 1e6); +y up",
            pixel_frame = "capture PNG pixels, origin top-left, +y down",
            capture_size_px = new { width, height },
            mm_to_px = new[] { new[] { R(fit.A), R(fit.B), R(fit.Tx) }, new[] { R(fit.C), R(fit.D), R(fit.Ty) } },
            px_to_mm = new[] { new[] { R(inverse.A), R(inverse.B), R(inverse.Tx) }, new[] { R(inverse.C), R(inverse.D), R(inverse.Ty) } },
            px_per_mm = R(Math.Sqrt(Math.Abs(fit.Det))),
            region_nm = regionNm,
            region_px = regionPx,
            accuracy_px = 1,
            accuracy = "+-1 px: PCBLocationToClient returns whole client pixels (Altium's rounding vs truncation convention is not determined); "
                + "check_residual_px compares Altium's transform with the fitted affine (Altium against itself), not against PNG content",
            check_residual_px = Math.Round(residual, 3),
            fit_span_mm = spanMm,
            usage = "px = mm_to_px[0][0]*x_mm + mm_to_px[0][1]*y_mm + mm_to_px[0][2]; py likewise with row 1"
        };
    }
}
