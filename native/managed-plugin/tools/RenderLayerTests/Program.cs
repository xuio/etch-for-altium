using System.Text.Json;
using Etch.Plugin;
using Row = Etch.Plugin.RenderLayerResolver.StackRow;
using Candidate = Etch.Plugin.RenderLayerResolver.Candidate;

// Table test for RenderLayerResolver (layer-name resolution and the 2d affine). Prints the passed
// case names as JSON; any failure throws (non-zero exit). Layer ids are the TV6_Layer values.
var passed = new List<string>();
void Check(string name, bool result) { if (!result) throw new Exception("FAILED: " + name); passed.Add(name); }
const int Top = 1, Mid1 = 2, Bottom = 32, Plane1 = 39;
// The fixed-name lookup is the production table (RenderLayerResolver.FixedName = RenderActions.CanonicalLayer);
// only the V6 ids are test-side (non-copper fixed layers get distinct ids outside the copper range).
Candidate? Fixed(string name) => RenderLayerResolver.FixedName(name) switch
{
    null => null,
    "Top Layer" => new(Top, "Top Layer", "fixed-name", null),
    "Bottom Layer" => new(Bottom, "Bottom Layer", "fixed-name", null),
    var other => new(1000 + other.Sum(c => c), other, "fixed-name", null)
};
RenderLayerResolver.Resolution One(string name, Row[] stack) => RenderLayerResolver.ResolveOne(name, stack, Fixed(name));
bool Ok(RenderLayerResolver.Resolution r, int id, string match, int? position) => r.Error is null && r.Layers.Length == 1 && r.Layers[0].LayerId == id && r.Layers[0].Match == match && r.Layers[0].Position == position;

// Review case A: a stack layer literally named L3 that is the 4th copper layer.
Row[] named = [new(Top, "L1", 1, "signal", null), new(Mid1, "L2", 2, "signal", 1), new(Plane1, "GND", 3, "plane", 1),
               new(Mid1 + 1, "L3", 4, "signal", 2), new(Mid1 + 2, "L4", 5, "signal", 3), new(Bottom, "L5", 6, "signal", null)];
foreach (var request in new[] { "L3", "l_3", "L-3", "L 3" })
{
    var r = One(request, named);
    Check("name_vs_position_ambiguous_" + request, r.Error == "AMBIGUOUS_LAYER" && r.Candidates.Select(c => c.LayerId).Distinct().OrderBy(x => x).SequenceEqual(new[] { Mid1 + 1, Plane1 }));
}
Check("name_and_position_agree_L2", Ok(One("L2", named), Mid1, "stack-name", 2));
Check("plane_by_name", Ok(One("gnd", named), Plane1, "stack-name", 3));
Check("plane_generic", Ok(One("Internal Plane 1", named), Plane1, "v6-generic", 3));
Check("plane_short_generic", Ok(One("Plane1", named), Plane1, "v6-generic", 3));
Check("position_past_named_range", Ok(One("L6", named), Bottom, "copper-position", 6));
Check("fixed_top_agrees_with_stack_L1", Ok(One("Top Layer", named), Top, "fixed-name", 1));
var unknown = One("L7", named);
Check("unknown_position", unknown.Error == "UNKNOWN_LAYER" && unknown.Layers.Length == 0);
Check("unknown_name", One("Bogus", named).Error == "UNKNOWN_LAYER");

// Writer layer names (RoomActions.SetLayer input and every readback compare): one spelling rule, Altium's spelling in output.
Check("writer_layer_multi_layer_spellings", new[] { "Multi Layer", "Multi-Layer", "multilayer", "MULTI-LAYER" }.All(r => RenderLayerResolver.SameLayerName(r, "Multi-Layer")));
Check("writer_layer_keep_out_spellings", RenderLayerResolver.SameLayerName("Keep Out Layer", "Keep-Out Layer") && RenderLayerResolver.SameLayerName("keepoutlayer", "Keep-Out Layer"));
Check("writer_layer_different_layers_differ", !RenderLayerResolver.SameLayerName("Top Layer", "Bottom Layer") && !RenderLayerResolver.SameLayerName("Mechanical 1", "Mechanical 11"));
Check("writer_layer_underscore_significant", !RenderLayerResolver.SameLayerName("Multi_Layer", "Multi-Layer"));
Check("writer_layer_null_never_matches", !RenderLayerResolver.SameLayerName("Top Layer", null) && !RenderLayerResolver.SameLayerName(null, "Top Layer"));
Check("writer_layer_fixed_name_uses_same_key", RenderLayerResolver.FixedName("Multi Layer") == "Multi-Layer" && RenderLayerResolver.NameKey("Multi Layer") == RenderLayerResolver.NameKey("Multi-Layer"));

// Skipped Mid-Layer numbers: the stack uses MidLayer1 and MidLayer3 only.
Row[] skipped = [new(Top, "Top", 1, "signal", null), new(Mid1, "Sig A", 2, "signal", 1), new(Mid1 + 2, "Sig B", 3, "signal", 3), new(Bottom, "Bottom", 4, "signal", null)];
Check("skipped_mid_generic_3", Ok(One("Mid-Layer 3", skipped), Mid1 + 2, "v6-generic", 3));
Check("skipped_mid_generic_2_unknown", One("Mid-Layer 2", skipped).Error == "UNKNOWN_LAYER");
Check("skipped_mid_position_3", Ok(One("L3", skipped), Mid1 + 2, "copper-position", 3));
Check("top_is_not_midlayer0", One("MidLayer0", skipped).Error == "UNKNOWN_LAYER");

// A stack name that literally reads "Mid-Layer 2" on MidLayer3 while MidLayer2 exists.
Row[] renumbered = [new(Top, "Top", 1, "signal", null), new(Mid1 + 1, "Inner", 2, "signal", 2), new(Mid1 + 2, "Mid-Layer 2", 3, "signal", 3), new(Bottom, "Bottom", 4, "signal", null)];
Check("literal_generic_name_conflict", One("Mid-Layer 2", renumbered).Error == "AMBIGUOUS_LAYER");
Check("generic_number_ignores_stack_name", Ok(One("Mid-Layer 3", renumbered), Mid1 + 2, "v6-generic", 3));

// Mid-Layer / Internal Plane: the same layer named by stack name, Mid-Layer n / Internal Plane n (V6 id) or L<n>
// resolves to one layer when every matching rule agrees, else AMBIGUOUS_LAYER (sessionI3 item 5).
Row[] mids = [new(Top, "Top", 1, "signal", null), new(Mid1, "SIG1", 2, "signal", 1), new(Mid1 + 1, "Mid-Layer 1", 3, "signal", 2),
              new(Plane1, "Internal Plane 2", 4, "plane", 1), new(Plane1 + 1, "PWR", 5, "plane", 2), new(Mid1 + 2, "L3", 6, "signal", 3), new(Bottom, "Bottom", 7, "signal", null)];
var midName = One("Mid-Layer 1", mids);
Check("mid_name_vs_v6_id_ambiguous", midName.Error == "AMBIGUOUS_LAYER" && midName.Candidates.Select(c => (c.LayerId, c.Match)).OrderBy(c => c.LayerId)
    .SequenceEqual(new[] { (Mid1, "v6-generic"), (Mid1 + 1, "stack-name") }));
Check("mid_name_vs_v6_id_ambiguous_spellings", new[] { "MidLayer1", "mid_layer_1", "MID LAYER 1" }.All(r => One(r, mids).Error == "AMBIGUOUS_LAYER"));
Check("mid_by_stack_name", Ok(One("SIG1", mids), Mid1, "stack-name", 2));
Check("mid_by_v6_id_unshadowed", Ok(One("Mid-Layer 2", mids), Mid1 + 1, "v6-generic", 3));
Check("mid_by_position", Ok(One("L2", mids), Mid1, "copper-position", 2));
var midL3 = One("L3", mids);
Check("mid_name_vs_position_ambiguous", midL3.Error == "AMBIGUOUS_LAYER" && midL3.Candidates.Select(c => c.LayerId).Distinct().OrderBy(x => x).SequenceEqual(new[] { Mid1 + 1, Mid1 + 2 }));
Check("mid_v6_id_of_layer_named_L3", Ok(One("Mid-Layer 3", mids), Mid1 + 2, "v6-generic", 6));
var planeName = One("Internal Plane 2", mids);
Check("plane_name_vs_v6_id_ambiguous", planeName.Error == "AMBIGUOUS_LAYER" && planeName.Candidates.Select(c => c.LayerId).Distinct().OrderBy(x => x).SequenceEqual(new[] { Plane1, Plane1 + 1 }));
Check("plane_by_position", Ok(One("L4", mids), Plane1, "copper-position", 4));
Row[] agree = [new(Top, "Top", 1, "signal", null), new(Mid1, "Mid-Layer 1", 2, "signal", 1), new(Bottom, "Bottom", 3, "signal", null)];
Check("mid_name_and_v6_id_agree", Ok(One("Mid-Layer 1", agree), Mid1, "stack-name", 2) && Ok(One("MidLayer1", agree), Mid1, "stack-name", 2));
Row[] fakeTop = [new(Top, "TOP", 1, "signal", null), new(Mid1, "Top Layer", 2, "signal", 1), new(Bottom, "Bottom", 3, "signal", null)];
Check("fixed_name_vs_mid_stack_name_ambiguous", One("Top Layer", fakeTop).Error == "AMBIGUOUS_LAYER");
// The stub is the production table: '_' is not a fixed-name separator, so top_layer falls through to the stack name.
Check("fixed_stub_is_production_table", RenderLayerResolver.FixedName("TOP-LAYER") == "Top Layer" && RenderLayerResolver.FixedName("top_layer") is null
    && RenderLayerResolver.FixedName("Mid-Layer 1") is null && Ok(One("top_layer", fakeTop), Mid1, "stack-name", 2));

// Case/separator collisions inside the stack itself.
Row[] collide = [new(Top, "Top", 1, "signal", null), new(Plane1, "GND-1", 2, "plane", 1), new(Plane1 + 1, "gnd_1", 3, "plane", 2), new(Bottom, "Bottom", 4, "signal", null)];
var both = One("GND 1", collide);
Check("separator_case_collision", both.Error == "AMBIGUOUS_LAYER" && both.Candidates.Length == 2 && both.Candidates.All(c => c.Match == "stack-name"));
Row[] slashes = [new(Top, "Top", 1, "signal", null), new(Plane1, "GND/PWR", 2, "plane", 1), new(Plane1 + 1, "GND PWR", 3, "plane", 2), new(Bottom, "Bottom", 4, "signal", null)];
Check("slash_is_not_a_separator", Ok(One("GND PWR", slashes), Plane1 + 1, "stack-name", 3) && Ok(One("GND/PWR", slashes), Plane1, "stack-name", 2));

// Capture/resource file layer token: stack layers that slug alike stay distinct via -L<n>; fixed names keep the name.
string SlugLike(string value) => string.Concat(value.Select(c => char.IsLetterOrDigit(c) || "._-".Contains(c) ? c : '-')).Trim('-');
var gndSlash = One("GND/PWR", slashes).Layers[0]; var gndSpace = One("GND PWR", slashes).Layers[0];
var fileSlash = RenderLayerResolver.FileLayer(gndSlash.Name, gndSlash.Match, gndSlash.Position);
var fileSpace = RenderLayerResolver.FileLayer(gndSpace.Name, gndSpace.Match, gndSpace.Position);
Check("file_layer_slug_collision_split", SlugLike(gndSlash.Name) == SlugLike(gndSpace.Name) && SlugLike(fileSlash) != SlugLike(fileSpace)
    && fileSlash == "GND/PWR-L2" && fileSpace == "GND PWR-L3");
var topFixed = One("Top Layer", named).Layers[0];
Check("file_layer_fixed_name_unsuffixed", RenderLayerResolver.FileLayer(topFixed.Name, topFixed.Match, topFixed.Position) == "Top Layer");

// DUPLICATE_LAYER: two names for one layer; first error wins; success keeps request order.
var dup = RenderLayerResolver.ResolveAll(["Top Layer", "L1"], named, Fixed);
Check("duplicate_top_layer_vs_L1", dup.Error == "DUPLICATE_LAYER" && dup.Requested == "L1" && dup.Candidates.All(c => c.LayerId == Top));
Check("first_error_wins", RenderLayerResolver.ResolveAll(["Bogus", "L3"], named, Fixed).Error == "UNKNOWN_LAYER");
var set = RenderLayerResolver.ResolveAll(["L2", "GND", "L6"], named, Fixed);
Check("ordered_set", set.Error is null && set.Layers.Select(c => c.Position).SequenceEqual(new int?[] { 2, 3, 6 }));

// Affine: synthetic integer readbacks of a y-flipped 78.45 px/mm view fit within quantisation; px_to_mm inverts mm_to_px.
(int, int) Px(double x, double y) => ((int)Math.Round(78.45 * x - 3100.2), (int)Math.Round(-78.45 * y + 9050.7));
var span = Math.Round(20000 / 78.45);
var fit = RenderLayerResolver.Affine.FromProbes(Px(40, 100), Px(40 + span, 100), Px(40, 100 + span), 40, 100, span);
Check("affine_scale_from_whole_pixels", Math.Abs(fit.A - 78.45) <= 1 / span && Math.Abs(fit.D + 78.45) <= 1 / span && fit.B == 0 && fit.C == 0);
var probe = fit.Apply(12.5, 133.25);
var expected = (78.45 * 12.5 - 3100.2, -78.45 * 133.25 + 9050.7);
Check("affine_within_one_px", Math.Abs(probe.X - expected.Item1) <= 1 && Math.Abs(probe.Y - expected.Item2) <= 1);
foreach (var m in new[] { fit, new RenderLayerResolver.Affine(16.1, 0.3, -12, -0.2, -15.9, 900), new RenderLayerResolver.Affine(0, 50, 10, -50, 0, 20) })
{
    var inverse = m.Inverse();
    foreach (var (x, y) in new[] { (0.0, 0.0), (12.5, -7.25), (-300.0, 412.0) })
    {
        var px = m.Apply(x, y);
        var back = inverse.Apply(px.X, px.Y);
        Check($"px_to_mm_inverts_mm_to_px_{passed.Count}", Math.Abs(back.X - x) < 1e-9 && Math.Abs(back.Y - y) < 1e-9);
    }
}
// SchDoc region crop arithmetic (RenderSchRegionMath.cs): int32 safety, sheet check, crop origin + clamping, mil->mm.
Check("sch_arg_tcoord_fits", SchRegionMath.ToArg(16535.4, 10_000) == 165_354_000);
Check("sch_arg_overflow_is_null", SchRegionMath.ToArg(1_000_000, 10_000) is null && SchRegionMath.ToArg(-214_749, 10_000) is null && SchRegionMath.ToArg(214_748, 10_000) is not null);
Check("sch_fit_span_default", SchRegionMath.FitSpan(8000, 5000, 0.74, 10_000) == Math.Round(20000 / 0.74));
Check("sch_fit_span_capped_by_int32", SchRegionMath.FitSpan(200_000, 0, 0.01, 10_000) is { } capped && capped < 200_000 && SchRegionMath.ToArg(200_000 + capped, 10_000) is not null);
Check("sch_fit_span_none_far_out", SchRegionMath.FitSpan(214_700, 0, 0.74, 10_000) is null);
Check("sch_region_on_sheet", SchRegionMath.RegionSheetProblem([-50, -50, 100, 100], 16535.4, 11692.9) is null);
Check("sch_region_off_sheet", SchRegionMath.RegionSheetProblem([20000, 0, 21000, 500], 16535.4, 11692.9) is not null && SchRegionMath.RegionSheetProblem([0, -900, 100, -1], 16535.4, 11692.9) is not null);
var (wantedA, cropA) = SchRegionMath.Crop((120, 40), (300, 210), -7, 25, 1000, 800);
Check("sch_crop_subtracts_client_origin", wantedA == System.Drawing.Rectangle.FromLTRB(113, 65, 294, 236) && cropA == wantedA);
var (wantedB, cropB) = SchRegionMath.Crop((900, -30), (-50, 500), 0, 0, 800, 400);
Check("sch_crop_clamped_to_canvas", wantedB == System.Drawing.Rectangle.FromLTRB(-50, -30, 901, 501) && cropB == System.Drawing.Rectangle.FromLTRB(0, 0, 800, 400));
Check("sch_png_shift", SchRegionMath.PngShift(-7, 25, cropA) == (-120, -40));
var milFit = new RenderLayerResolver.Affine(0.7404, 0, -3.5, 0, -0.7404, 1200.25);
var mmFit = SchRegionMath.MilsToMm(milFit);
var viaMm = mmFit.Apply(1000 * 0.0254, 1500 * 0.0254); var viaMil = milFit.Apply(1000, 1500);
Check("sch_mm_affine_equals_mil_affine", Math.Abs(viaMm.X - viaMil.X) < 1e-9 && Math.Abs(viaMm.Y - viaMil.Y) < 1e-9);

// Position proof on synthetic frames (0.1 px/mil: pitch 10 px, scan window = whole frame: +-399 px in x, +-299 px in y). Background #FFFCF8, ink #000080, body fill #FFFFB0.
const int W = 400, H = 300, Bg = 0xFFFCF8, Ink = 0x000080, Fill = 0xFFFFB0, Grid = 0xC8C8C8;
int[] NewFrame() => Enumerable.Repeat(Bg, W * H).ToArray();
void HLine(int[] f, int y, int x1, int x2, int c = Ink) { for (var x = x1; x <= x2; x++) f[y * W + x] = c; }
void VLine(int[] f, int x, int y1, int y2, int c = Ink) { for (var y = y1; y <= y2; y++) f[y * W + x] = c; }
(double X, double Y) Map(double xm, double ym) => (xm / 10.0, 300 - ym / 10.0);
Func<double, double, (double X, double Y)> Shift(int dx, int dy) => (x, y) => { var p = Map(x, y); return (p.X + dx, p.Y + dy); };
SchRegionMath.ProofResult Prove(IEnumerable<SchRegionMath.Segment> s, int[] f, Func<double, double, (double X, double Y)>? map = null, double pxPerMil = 0.1) => SchRegionMath.Prove(s, map ?? Map, f, W, H, Bg, pxPerMil);
SchRegionMath.Segment HSeg(string n, double y, double x1, double x2) => new(n, x1, y, x2, y);
SchRegionMath.Segment VSeg(string n, double x, double y1, double y2) => new(n, x, y1, x, y2);
// A part: outlined filled body px [100,180]x[60,180] (outline ink, fill inside), 4 pins on the left at 100 mil pitch, 1 pin at the top.
var frame = NewFrame();
for (var y = 61; y < 180; y++) for (var x = 101; x < 180; x++) frame[y * W + x] = Fill;
HLine(frame, 60, 100, 180); HLine(frame, 180, 100, 180); VLine(frame, 100, 60, 180); VLine(frame, 180, 60, 180);
foreach (var py in new[] { 90, 100, 110, 120 }) HLine(frame, py, 60, 99);
VLine(frame, 140, 30, 59);
var part = new List<SchRegionMath.Segment>(SchRegionMath.RectangleEdges("U1/body", 1000, 1200, 1800, 2400));
foreach (var (py, n) in new[] { (90, 1), (100, 2), (110, 3), (120, 4) }) part.Add(SchRegionMath.PinLine($"U1.{n}", 1000, 3000 - py * 10, 400, 2)!);
part.Add(SchRegionMath.PinLine("U1.5", 1400, 2400, 300, 1)!);
Check("sch_pin_line_from_location_length_orientation", SchRegionMath.PinLine("p", 1000, 2100, 400, 2) == new SchRegionMath.Segment("p", 1000, 2100, 600, 2100) && SchRegionMath.PinLine("p", 0, 0, 1, 7) is null);
Check("sch_dominant_background", SchRegionMath.Dominant(frame) == Bg);
var good = Prove(part, frame);
Check("sch_proof_passes_true_mapping", good.Passed && !good.Ambiguous && good.AxesVerified.SequenceEqual(new[] { "x", "y" }) && good.Axes.All(a => a.PeakOffsetPx == 0));
Check("sch_proof_records_peak_and_second_best", good.Axes.Single(a => a.Axis == "y") is { Peak: 6, SecondBest: var sy } && sy * 2 <= 6 && good.Axes.Single(a => a.Axis == "x").WindowPx == W - 1 && good.Axes.Single(a => a.Axis == "y").WindowPx == H - 1);
var shiftedY = Prove(part, frame, Shift(0, 6));
Check("sch_proof_fails_offset_y", !shiftedY.Passed && !shiftedY.AxesVerified.Contains("y"));
var shiftedX = Prove(part, frame, Shift(6, 0));
Check("sch_proof_fails_offset_x", !shiftedX.Passed && !shiftedX.AxesVerified.Contains("x"));
Check("sch_proof_within_tolerance", Prove(part, frame, Shift(2, -2)).Passed);
Check("sch_proof_needs_both_axes", !Prove(part.Where(s => s.Axis == "y"), frame).Passed);
Check("sch_proof_skips_offframe", Prove([HSeg("far", 0, 90000, 91000)], frame).Checked == 0);
// Item 1 aliasing: a pitch-aliased offset (one 100 mil pin pitch = 10 px) must not pass; old proof passed all three.
var pins = NewFrame();
foreach (var py in new[] { 100, 110, 120, 130, 140, 150 }) HLine(pins, py, 60, 160);
VLine(pins, 250, 40, 200); VLine(pins, 330, 40, 200);
var pinSegs = new[] { 100, 110, 120, 130, 140, 150 }.Select((py, n) => HSeg($"J1.{n + 1}", 3000 - py * 10, 600, 1600)).Concat([VSeg("w1", 2500, 1000, 2600), VSeg("w2", 3300, 1000, 2600)]).ToList();
var aliasedPins = Prove(pinSegs.Where(s => s.Source != "J1.6"), pins, Shift(0, 10));
Check("sch_alias_periodic_pins_refused", !aliasedPins.Passed && aliasedPins.Ambiguous && Math.Abs(aliasedPins.Axes.Single(a => a.Axis == "y").SecondBestOffsetPx + 10) <= 1);
// Genuinely ambiguous: a pin column with no aperiodic anchor (no body edge) scores 6 vs 5 at one pitch -> still refused.
Check("sch_alias_periodic_pins_without_anchor_ambiguous", Prove(pinSegs, pins) is { Passed: false, Ambiguous: true });
// Review U6b D1: a 26-pin single-column connector with its outlined body (pins px y 20..270, body px [100,180]x[10,280]). Input
// ordered nearest the centre first (as SchProofSegments does), so the body's top/bottom edges come last; they and the column-end
// pins get reserved slots: y scores 16 vs 13 at one pitch -> passes; the mapping one pitch off is still refused.
var connector = NewFrame();
for (var y = 11; y < 280; y++) for (var x = 101; x < 180; x++) connector[y * W + x] = Fill;
HLine(connector, 10, 100, 180); HLine(connector, 280, 100, 180); VLine(connector, 100, 10, 280); VLine(connector, 180, 10, 280);
var connectorPys = Enumerable.Range(0, 26).Select(i => 20 + 10 * i).ToArray();
foreach (var py in connectorPys) HLine(connector, py, 60, 99);
var connectorSegs = connectorPys.Select((py, n) => SchRegionMath.PinLine($"J2.{n + 1}", 1000, 3000 - py * 10, 400, 2)!)
    .Concat(SchRegionMath.RectangleEdges("J2/body", 1000, 200, 1800, 2900)).OrderBy(s => Math.Abs((s.Y1 + s.Y2) / 2 - 1550)).ToList();
var connectorProof = Prove(connectorSegs, connector);
Check("sch_single_column_connector_26_pins_passes", connectorProof.Passed && !connectorProof.Ambiguous && connectorProof.Axes.Single(a => a.Axis == "y") is { Checked: 16, Peak: 16, SecondBest: 13 }
    && connectorProof.Segments.Count(s => s.Source is "J2.1" or "J2.26" or "J2/body/top" or "J2/body/bottom") == 4);
Check("sch_single_column_connector_pitch_offset_refused", Prove(connectorSegs, connector, Shift(0, 10)) is { Passed: false, Ambiguous: true } && Prove(connectorSegs, connector, Shift(0, -10)) is { Passed: false });
Check("sch_single_column_connector_without_reservation_ambiguous", SchRegionMath.Prove(connectorSegs.Select(s => s with { Anchor = false }), Map, connector, W, H, Bg, 0.1, maxPerAxis: 24) is { Passed: false, Ambiguous: true });
var selection = SchRegionMath.ProofSelection(connectorSegs.Where(s => s.Axis == "y").ToList(), s => s, 4);
Check("sch_proof_selection_reserves_anchors_then_column_ends", selection.Select(s => s.Source).Order().SequenceEqual(new[] { "J2.1", "J2.26", "J2/body/bottom", "J2/body/top" }));
// Repeated parts: two identical outlined bodies 350 mil apart (inside the +-40 px scan window); a mapping off by one part spacing lands part A's edges on part B.
var twins = NewFrame();
foreach (var x0 in new[] { 60, 95 }) { VLine(twins, x0, 60, 180); VLine(twins, x0 + 20, 60, 180); }
HLine(twins, 60, 60, 80); HLine(twins, 180, 60, 80); HLine(twins, 60, 95, 115); HLine(twins, 180, 95, 115);
var partA = SchRegionMath.RectangleEdges("A/body", 600, 1200, 800, 2400);
Check("sch_alias_repeated_parts_refused", Prove(partA, twins, Shift(35, 0)) is { Passed: false, Ambiguous: true });
Check("sch_repeated_parts_true_offset_passes", Prove(partA.Concat(SchRegionMath.RectangleEdges("B/body", 950, 1200, 1150, 2400)), twins).Passed);
// sessionI5 item 2: twins 1500 mil = 150 px apart (> the old +-max(2 x pitch, 40) px window): the alias is still seen and refused.
var farTwins = NewFrame();
foreach (var x0 in new[] { 60, 210 }) { VLine(farTwins, x0, 60, 180); VLine(farTwins, x0 + 20, 60, 180); HLine(farTwins, 60, x0, x0 + 20); HLine(farTwins, 180, x0, x0 + 20); }
var farAlias = Prove(partA, farTwins);
Check("sch_alias_far_repeated_part_refused", farAlias is { Passed: false, Ambiguous: true } && Math.Abs(farAlias.Axes.Single(a => a.Axis == "x").SecondBestOffsetPx - 150) <= 2);
Check("sch_scan_window_is_crop_extent", SchRegionMath.Prove(partA, Map, farTwins, W, H, Bg, 0.1, scanWidth: 200, scanHeight: 150).Axes.Select(a => a.WindowPx).SequenceEqual(new[] { 199, 149 }));
Check("sch_far_repeated_parts_true_offset_passes", Prove(partA.Concat(SchRegionMath.RectangleEdges("B/body", 2100, 1200, 2300, 2400)), farTwins).Passed);
// Grid: a visible line grid every 10 px and no primitives; nothing may verify uniquely.
var grid = NewFrame();
for (var g = 0; g < H; g += 10) HLine(grid, g, 0, W - 1, Grid);
for (var g = 0; g < W; g += 10) VLine(grid, g, 0, H - 1, Grid);
Check("sch_alias_grid_refused", !Prove(part, grid).Passed && !Prove(pinSegs, grid).Passed);
// Pitch below 4 x tolerance: refused up front with the reason.
Check("sch_pitch_too_small_refused", Prove(part, frame, pxPerMil: 0.07) is { Passed: false, Ambiguous: true, Reason: var why } && why.Contains("pitch"));
// Item 2: a filled body and adjacent pin text are not lines.
Check("sch_filled_area_is_not_a_line", !SchRegionMath.LineAt(frame, W, H, Bg, 140, 120, "y") && !SchRegionMath.LineAt(frame, W, H, Bg, 140, 64, "y") && SchRegionMath.LineAt(frame, W, H, Bg, 140, 60, "y"));
var unoutlined = NewFrame();
for (var y = 60; y < 180; y++) for (var x = 100; x < 180; x++) unoutlined[y * W + x] = Fill;
Check("sch_fill_background_boundary_is_not_a_line", !Prove(SchRegionMath.RectangleEdges("U1/body", 1000, 1200, 1800, 2400), unoutlined).Passed);
var text = NewFrame();
for (var cx = 60; cx < 160; cx += 8) HLine(text, 100, cx, cx + 3);                     // glyph strokes where a pin line would be
VLine(text, 250, 40, 200);
Check("sch_pin_text_is_not_a_line", Prove([HSeg("U1.1", 2000, 600, 1600), VSeg("w", 2500, 1000, 2600)], text) is { Passed: false } t && t.Axes.Single(a => a.Axis == "y").Peak == 0);
// 3/4 verified passes, 2/3 fails (non-periodic vertical lines; one horizontal pin pins y).
var quarter = NewFrame();
foreach (var x in new[] { 250, 290, 345 }) VLine(quarter, x, 40, 120);
HLine(quarter, 150, 100, 200);
var ySeg = HSeg("h", 1500, 1000, 2000);
Check("sch_three_of_four_passes", Prove(new[] { 250, 290, 345, 380 }.Select(x => VSeg($"v{x}", x * 10, 1800, 2600)).Append(ySeg), quarter).Passed);
Check("sch_two_of_three_fails", !Prove(new[] { 250, 290, 380 }.Select(x => VSeg($"v{x}", x * 10, 1800, 2600)).Append(ySeg), quarter).Passed);
Check("sch_clearly_lower", SchRegionMath.ClearlyLower(2, 1) && !SchRegionMath.ClearlyLower(1, 1) && SchRegionMath.ClearlyLower(19, 15) && !SchRegionMath.ClearlyLower(6, 5) && !SchRegionMath.ClearlyLower(20, 18));
// Item 3: background = native sheet colour when present in the crop, else the crop's mode (not the off-sheet grey of the canvas).
var bgFrame = Enumerable.Repeat(0x808080, W * H).ToArray();
for (var y = 0; y < 100; y++) for (var x = 0; x < 100; x++) bgFrame[y * W + x] = Bg;
var crop = new System.Drawing.Rectangle(0, 0, 100, 100);
Check("sch_background_native_sheet_colour", SchRegionMath.Background(bgFrame, W, H, crop, Bg) == (Bg, "native sheet area colour"));
Check("sch_background_crop_mode_not_canvas", SchRegionMath.Dominant(bgFrame) == 0x808080 && SchRegionMath.Background(bgFrame, W, H, crop, null).Rgb == Bg && SchRegionMath.Background(bgFrame, W, H, crop, 0x00FF00).Rgb == Bg);
Check("sch_colorref_to_rgb", SchRegionMath.ColorRefToRgb(0xF8FCFF) == 0xFFFCF8);
// Item 4: DPI decisions (host = one 144 DPI monitor, system-aware window and thread).
Check("sch_dpi_host_system_aware_144_allowed", SchRegionMath.DpiProblem(144, 144, 1, 1, true, 144) is null && SchRegionMath.DpiProblem(96, 96, 0, 0, true, 96) is null);
Check("sch_dpi_unaware_window_on_144_refused", SchRegionMath.DpiProblem(96, 144, 0, 1, true, 144) is not null);
Check("sch_dpi_system_aware_other_monitor_refused", SchRegionMath.DpiProblem(144, 96, 1, 1, true, 144) is not null);
Check("sch_dpi_per_monitor_allowed", SchRegionMath.DpiProblem(120, 144, 2, 2, true, 96) is null);
Check("sch_dpi_unaware_thread_refused", SchRegionMath.DpiProblem(144, 144, 1, 0, true, 144) is not null && SchRegionMath.DpiProblem(144, 144, 1, -1, true, 144) is not null);
Check("sch_dpi_system_aware_thread_on_other_dpi_monitor_refused", SchRegionMath.DpiProblem(144, 144, 2, 1, true, 96) is { } why4 && why4.Contains("system-DPI-aware")
    && SchRegionMath.DpiProblem(144, 144, 2, 1, true, 144) is null && SchRegionMath.DpiProblem(144, 144, 2, 2, true, 96) is null);
Check("sch_dpi_crop_off_monitor_refused", SchRegionMath.DpiProblem(144, 144, 1, 1, false, 144) is not null);
// Item 5/6: obscuring windows and host decisions.
var cropScreen = new System.Drawing.Rectangle(500, 400, 300, 200);
SchRegionMath.WindowInfo Win(string c, int x, int y, bool visible = true, bool cloaked = false, bool min = false) => new(c, new System.Drawing.Rectangle(x, y, 100, 100), visible, cloaked, min, "above the canvas");
var canvasVisible = new System.Drawing.Rectangle(400, 300, 600, 400);
var covering = SchRegionMath.Obscuring([Win("TFloatingToolbar", 750, 550), Win("Hidden", 600, 450, visible: false), Win("Cloaked", 600, 450, cloaked: true), Win("Min", 600, 450, min: true), Win("Away", 0, 0), Win("LayeredTransparent", 450, 350)], cropScreen, canvasVisible);
Check("sch_obscured_names_covering_windows", covering.Select(w => w.Class).SequenceEqual(new[] { "TFloatingToolbar", "LayeredTransparent" }));
Check("sch_layered_alpha_zero_window_not_covering", SchRegionMath.Obscuring([Win("LayeredTransparent", 450, 350) with { FullyTransparent = true }, Win("LayeredOpaque", 450, 350)], cropScreen, canvasVisible).Select(w => w.Class).SequenceEqual(new[] { "LayeredOpaque" }));
Check("sch_unobscured_when_clear", SchRegionMath.Obscuring([Win("Away", 0, 0), Win("Edge", 800, 400)], cropScreen, canvasVisible).Length == 0);
// sessionI5 item 1 (host 2026-12-03: a docked TDxpSideBar sibling of TSCHView_GraphicalForm refused --part U500 / whole sheet).
// Main window client 0,0-1400,900; the document form 0,0-1000,900 lies partly UNDER a docked side bar 960,0-1400,900 (its
// window rect overlaps the ancestor form), the canvas's visible client area is clipped to 0,0-960,900 by the form/parent.
SchRegionMath.WindowInfo Rect(string c, int l, int t, int r, int b) => new(c, System.Drawing.Rectangle.FromLTRB(l, t, r, b), true, false, false, "above ancestor TSCHView_GraphicalForm");
var visibleArea = SchRegionMath.VisibleArea([System.Drawing.Rectangle.FromLTRB(0, 30, 1000, 900), System.Drawing.Rectangle.FromLTRB(0, 0, 960, 900), System.Drawing.Rectangle.FromLTRB(0, 0, 1400, 900)]);
Check("sch_visible_area_is_client_intersection", visibleArea == System.Drawing.Rectangle.FromLTRB(0, 30, 960, 900) && SchRegionMath.VisibleArea([new(0, 0, 10, 10), new(20, 20, 5, 5)]).IsEmpty);
var wholeCrop = System.Drawing.Rectangle.FromLTRB(10, 40, 950, 890);
var sideBar = Rect("TDxpSideBar", 960, 0, 1400, 900);
Check("sch_docked_side_bar_beside_canvas_passes", SchRegionMath.Obscuring([sideBar], wholeCrop, visibleArea).Length == 0 && SchRegionMath.CropOutsideVisible(wholeCrop, visibleArea) is null);
// The crop rect itself reaching under the side bar (e.g. stale EditorBounds) is clipped for the overlap test but refused as outside the visible area.
var wideCrop = System.Drawing.Rectangle.FromLTRB(10, 40, 990, 890);
Check("sch_side_bar_over_ancestor_only_not_covering", SchRegionMath.Obscuring([sideBar], wideCrop, visibleArea).Length == 0 && SchRegionMath.CropOutsideVisible(wideCrop, visibleArea) is not null);
Check("sch_panel_overlapping_crop_refused", SchRegionMath.Obscuring([sideBar, Rect("TFloatingPanel", 800, 500, 1100, 700)], wholeCrop, visibleArea).Select(w => w.Class).SequenceEqual(new[] { "TFloatingPanel" }));
var smallCrop = System.Drawing.Rectangle.FromLTRB(100, 100, 400, 300);
Check("sch_panel_on_canvas_not_on_crop_passes", SchRegionMath.Obscuring([Rect("TFloatingPanel", 600, 500, 900, 800), Rect("Popup", 400, 300, 500, 400)], smallCrop, visibleArea).Length == 0
    && SchRegionMath.Obscuring([Rect("Popup", 399, 299, 500, 400)], smallCrop, visibleArea).Length == 1);
Check("sch_canvas_fit_inside_keeps_aspect_without_bands", SchRegionMath.FitInside(815, 1000, 1600, 1000) == (815, 1000) && SchRegionMath.FitInside(1630, 1000, 1600, 1000) == (1600, 982)
    && SchRegionMath.FitInside(2000, 1000, 1600, 1000) == (1600, 800) && SchRegionMath.FitInside(0, 10, 1600, 1000) == (1600, 1000));
Check("sch_refusal_window_title_redacts_documents", SchRegionMath.SafeWindowTitle("Sensor.SchDoc") == "(redacted: names a document)" && SchRegionMath.SafeWindowTitle(@"C:\x\y") == "(redacted: names a document)"
    && SchRegionMath.SafeWindowTitle("Properties") == "Properties" && SchRegionMath.SafeWindowTitle("  ") is null && SchRegionMath.SafeWindowTitle(new string('a', 70))!.Length == 63);
var o1 = new System.Drawing.Point(10, 20); var o2 = new System.Drawing.Point(10, 44);
Check("sch_host_canvas_allowed", SchRegionMath.HostProblem("SchView", true, false, o1, o2) is null);
Check("sch_host_parent_same_origin_allowed", SchRegionMath.HostProblem("TDocumentForm", false, true, o1, o1) is null);
Check("sch_host_parent_other_origin_refused", SchRegionMath.HostProblem("TDocumentForm", false, true, o1, o2) is not null);
Check("sch_host_foreign_refused", SchRegionMath.HostProblem("TPanelForm", true, false, o1, o1) is not null && SchRegionMath.HostProblem("SchView", false, false, o1, o1) is not null);
// Item 8: clamp to sheet, snap to the argument unit.
Check("sch_region_clamped_to_sheet", SchRegionMath.ClampToSheet([-50, -50, 100, 20000], 16535.4, 11692.9).SequenceEqual(new[] { 0, 0, 100, 11692.9 }));
Check("sch_snap_to_dxp_unit", SchRegionMath.Snap(12346, 0.1) == 12350 && SchRegionMath.SnapDown(27029, 0.1) == 27020 && SchRegionMath.Snap(12345.4, 10_000) == 12345 && SchRegionMath.ToArg(SchRegionMath.Snap(12346, 0.1), 0.1) == 1235);
Check("sch_wire_segments_axis_aligned", SchRegionMath.WireSegments("w", [(0, 0), (100, 0), (150, 50), (150, 300)]).Select(s => s.Source).SequenceEqual(new[] { "w#1", "w#3" }));
// vector (native SVG) region crop. test-board ADC sheet scene: sheet rect (0,-71040,99200,71040), A3 sheet 15500x11100 mils -> K 6.4.
var svgSheet = SchRegionMath.SvgSheetScale(0, -71040, 99200, 71040, 15500, 11100, out var svgProblem);
Check("sch_svg_sheet_scale_6_4", svgSheet is { K: 6.4 } && svgProblem is null);
Check("sch_svg_sheet_scale_axis_mismatch_refused", SchRegionMath.SvgSheetScale(0, -71040, 99200, 71040, 15500, 11000, out var mismatch) is null && mismatch!.Contains("differs per axis"));
Check("sch_svg_sheet_scale_degenerate_refused", SchRegionMath.SvgSheetScale(0, 0, 0, 71040, 15500, 11100, out _) is null);
var s64 = svgSheet!.Value;
Check("sch_svg_point_u500_body_corner", SchRegionMath.SvgPoint(s64, 5700, 6000) == (36480, -38400) && SchRegionMath.SvgPoint(s64, 0, 0) == (0, 0) && SchRegionMath.SvgPoint(s64, 15500, 11100) == (99200, -71040));
// U500 body rect in the native SVG: x 36480 y -38400 w 8960 h 14080 = mils [5700,3800,7100,6000]; corner order must not matter.
Check("sch_svg_viewbox_u500_body", SchRegionMath.SvgViewBox(s64, [7100, 6000, 5700, 3800]).SequenceEqual(new double[] { 36480, -38400, 8960, 14080 }));
var cropped = SchRegionMath.CropSvgRoot("<?xml version=\"1.0\"?>\n<svg version=\"1.1\" fill=\"none\" width=\"0\" height=\"0\" data-doc-id=\"X\">\n<g/></svg>", [36480, -38400, 8960, 14080], 35.56, 55.88);
Check("sch_svg_crop_root_tag", cropped.Contains("<svg width=\"35.56mm\" height=\"55.88mm\" viewBox=\"36480 -38400 8960 14080\" preserveAspectRatio=\"none\" version=\"1.1\" fill=\"none\" data-doc-id=\"X\">") && !cropped.Contains("width=\"0\"") && cropped.EndsWith("<g/></svg>"));
const string svgBody = "<g id = \"ePin_DDRSCWFK\" ><line x1=\"45440\" y1=\"-35840\" x2=\"46720\" y2=\"-35840\" stroke=\"#000000\"/>\n<text x = \"1\">AIN0N</text>\n</g>\n"
    + "<g id = \"eWire_KOHIMQJX\" ><line x1=\"32000\" y1=\"-30720\" x2=\"35200\" y2=\"-30720\" stroke=\"#000080\"/>\n</g>\n"
    + "<g id = \"eWire_OUUUVEPS\" ><line x1=\"32000\" y1=\"-28160\" x2=\"35200\" y2=\"-28160\" stroke=\"#000080\"/>\n</g>\n<g id = \"eLabel_AAAA\" ><line x1=\"1\" y1=\"1\" x2=\"2\" y2=\"2\"/></g>";
var drawn = SchRegionMath.SvgGroupEndpoints(svgBody);
Check("sch_svg_group_endpoints", drawn.Count == 4 && drawn["DDRSCWFK"].SequenceEqual(new[] { (45440d, -35840d), (46720d, -35840d) }) && drawn["OUUUVEPS"].Count == 2 && drawn["AAAA"].Count == 2);
// sessionI8: the native vector painter (production) writes bare UniqueId group ids and nests pin groups inside the component group.
const string metafileBody = "<g id = \"scene\" ><g id = \"DOCIDXXX\" ><line x1=\"0\" y1=\"0\" x2=\"1\" y2=\"1\"/>\n<g id = \"COMPUUID\" ><rect x = \"1\"/>"
    + "<g id = \"PINUUIDA\" ><line x1=\"45440\" y1=\"-35840\" x2=\"46720\" y2=\"-35840\" stroke=\"#000000\" vector-effect=\"non-scaling-stroke\"/>\n</g>\n"
    + "<line x1=\"36480\" y1=\"-38400\" x2=\"45440\" y2=\"-38400\"/></g>\n<g id = \"WIREUUID\" ><line x1=\"32000\" y1=\"-30720\" x2=\"35200\" y2=\"-30720\"/></g></g></g>";
var meta = SchRegionMath.SvgGroupEndpoints(metafileBody);
Check("sch_svg_metafile_bare_uid_nested_groups", meta["PINUUIDA"].SequenceEqual(new[] { (45440d, -35840d), (46720d, -35840d) }) && meta["COMPUUID"].SequenceEqual(new[] { (36480d, -38400d), (45440d, -38400d) })
    && meta["WIREUUID"].Count == 2 && meta["DOCIDXXX"].Count == 2 && !meta.ContainsKey("scene"));
Check("sch_svg_metafile_mapping_by_own_group", SchRegionMath.CheckSvgMapping(s64, [("PINUUIDA", "pin U500.2", [(7300, 5600)]), ("WIREUUID", "w1", [(5000, 4800), (5500, 4800)]), ("COMPUUID", "body", [(5700, 6000)])], meta) is { Passed: true, Checked: 4, ByUniqueId: 4 });
// sessionI8: the drawn sheet size is the native extent (Altium A3 = 15500 x 11100 mil), the ISO style table is the fallback only.
static double TCoordMm(int value) => value * 0.0254 / 10_000;
Check("sch_sheet_native_extent_wins_over_iso_style", SchRegionMath.ResolveSheetMm(155_000_000, 111_000_000, false, "eMil", "eSheetA3", true, TCoordMm, out var nw, out var nh, out var nsrc)
    && Math.Abs(nw - 393.7) < 1e-9 && Math.Abs(nh - 281.94) < 1e-9 && nsrc == "ISch_Document.GetState_SheetSizeX/Y");
Check("sch_sheet_style_table_only_when_native_unreadable", SchRegionMath.ResolveSheetMm(null, null, false, "eMil", "eSheetA3", true, TCoordMm, out var sw2, out var sh2, out var ssrc) && sw2 == 420 && sh2 == 297 && ssrc.StartsWith("sheet style table")
    && !SchRegionMath.ResolveSheetMm(null, null, true, "eMil", "eSheetA3", true, TCoordMm, out _, out _, out _));
// Hand values: pin hot end 46720/6.4 = 7300, -35840 -> 5600 mils; wires y 4800 and 4400 mils, x 5000..5500.
(string, string, (double X, double Y)[])[] natives = [("DDRSCWFK", "pin U500.2", [(7300, 5600)]), ("KOHIMQJX", "w1", [(5000, 4800), (5500, 4800)]), ("OUUUVEPS", "w2", [(5000, 4400), (5500, 4400)]), ("ABSENT", "w3", [(5000, 4800)])];
var svgGood = SchRegionMath.CheckSvgMapping(s64, natives, drawn);
Check("sch_svg_mapping_check_passes", svgGood.Passed && svgGood.Checked == 6 && svgGood.Matched == 6 && svgGood.ByUniqueId == 5 && svgGood.WorstMils == 0 && svgGood.Misses.Length == 0);
var shifted = SchRegionMath.CheckSvgMapping(s64, [("DDRSCWFK", "pin U500.2", [(7301, 5600)]), natives[1], natives[2]], drawn);
Check("sch_svg_mapping_check_one_mil_offset_refused", !shifted.Passed && shifted.Matched == 4 && shifted.Misses.Single().Contains("1 mil away"));
Check("sch_svg_mapping_check_absent_group_off_line_refused", !SchRegionMath.CheckSvgMapping(s64, [natives[0], natives[1], natives[2], ("ABSENT", "w3", [(1, 1)])], drawn).Passed);
Check("sch_svg_mapping_check_too_few_points_refused", !SchRegionMath.CheckSvgMapping(s64, natives.Take(2), drawn).Passed);
// sessionI9 (review U6c F1): portrait. Native extent 15500 x 11100 mil not swapped by Altium, drawn rect portrait -> 281.94 x 393.7 mm.
Check("sch_sheet_portrait_native_swapped_to_drawn", SchRegionMath.ResolveSheetMm(155_000_000, 111_000_000, false, "eMil", "eSheetA3", false, TCoordMm, out var pw, out var ph, out var psrc, orientTo: false)
    && Math.Abs(pw - 281.94) < 1e-9 && Math.Abs(ph - 393.7) < 1e-9 && psrc.EndsWith("(X/Y swapped to the drawn orientation)"));
Check("sch_sheet_portrait_native_already_portrait_kept", SchRegionMath.ResolveSheetMm(111_000_000, 155_000_000, false, "eMil", "eSheetA3", false, TCoordMm, out var qw, out var qh, out var qsrc, orientTo: false)
    && Math.Abs(qw - 281.94) < 1e-9 && Math.Abs(qh - 393.7) < 1e-9 && qsrc == "ISch_Document.GetState_SheetSizeX/Y");
Check("sch_sheet_portrait_style_table", SchRegionMath.ResolveSheetMm(null, null, false, "eMil", "eSheetA3", false, TCoordMm, out var tw, out var th, out _, orientTo: false) && tw == 297 && th == 420);
// Review U6c F8: 2000 x 1500 mil custom sheet = 50.8 x 38.1 mm in TCoord (20_000_000 x 15_000_000) and in declared mils (2000 x 1500).
Check("sch_sheet_small_custom_tcoord", SchRegionMath.TryInterpretExtentMm(20_000_000, 15_000_000, "eMil", TCoordMm, out var cw1, out var ch1) && Math.Abs(cw1 - 50.8) < 1e-9 && Math.Abs(ch1 - 38.1) < 1e-9);
Check("sch_sheet_small_custom_declared_mil_not_dxp", SchRegionMath.TryInterpretExtentMm(2000, 1500, "eMil", TCoordMm, out var cw2, out var ch2) && Math.Abs(cw2 - 50.8) < 1e-9 && Math.Abs(ch2 - 38.1) < 1e-9);
Check("sch_sheet_declared_dxp_trusted", SchRegionMath.TryInterpretExtentMm(2000, 1500, "eDXP", TCoordMm, out var cw3, out var ch3) && Math.Abs(cw3 - 508) < 1e-9 && Math.Abs(ch3 - 381) < 1e-9);
// Review U6c F4: drawn = visible, part 0 or current part, current display mode.
Check("sch_pin_drawn_filter", SchRegionMath.PinDrawn(false, 0, 2, 0, 0) && SchRegionMath.PinDrawn(false, 2, 2, 1, 1)
    && !SchRegionMath.PinDrawn(true, 2, 2, 0, 0) && !SchRegionMath.PinDrawn(false, 1, 2, 0, 0) && !SchRegionMath.PinDrawn(false, 2, 2, 1, 0));
// Aspect guard: A3 rect 99200 x 71040 (6.4/mil) = 15500/11100 = 1.396396 = 393.7/281.94 exactly; ISO 420/297 = 1.414141 -> 1.255 % off.
Check("sch_stamp_aspect_native_a3_ok", SchRegionMath.SheetAspectProblem(99200, 71040, 393.7, 281.94) is null && SchRegionMath.SheetAspectProblem(71040, 99200, 281.94, 393.7) is null);
Check("sch_stamp_aspect_iso_a3_refused", SchRegionMath.SheetAspectProblem(99200, 71040, 420, 297) is { } isoWhy && isoWhy.EndsWith("by 1.255 %"));
Check("sch_stamp_aspect_portrait_unswapped_refused", SchRegionMath.SheetAspectProblem(71040, 99200, 393.7, 281.94) is { } portWhy && portWhy.EndsWith("by 48.716 %"));
Check("sch_stamp_aspect_tolerance_0_2_percent", SchRegionMath.SheetAspectProblem(1000, 1000, 100.1, 100) is null && SchRegionMath.SheetAspectProblem(1000, 1000, 100.3, 100) is not null);
// F2: all 4 points match some drawn endpoint but none (or only 3) in their own group -> refused.
var anyOnly = SchRegionMath.CheckSvgMapping(s64, [("ABSENT1", "a1", [(5000, 4800), (5500, 4800)]), ("ABSENT2", "a2", [(5000, 4400), (5500, 4400)])], drawn);
Check("sch_svg_mapping_any_endpoint_only_refused", anyOnly is { Passed: false, Checked: 4, Matched: 4, ByUniqueId: 0, ByAnyEndpoint: 4 });
Check("sch_svg_mapping_three_own_one_any_refused", SchRegionMath.CheckSvgMapping(s64, [natives[0], natives[1], ("ABSENT", "w3", [(5000, 4400)])], drawn) is { Passed: false, Checked: 4, Matched: 4, ByUniqueId: 3 });
// F5: unexpected exception -> null + reason; an exception the caller marks as intended propagates.
Check("sch_vector_exception_falls_back", SchRegionMath.FallbackOnException<string>((out string? f) => throw new FormatException("bad number"), e => e is InvalidOperationException, out var fbWhy) is null
    && fbWhy == "exception: FormatException: bad number");
Check("sch_vector_failure_passes_through", SchRegionMath.FallbackOnException<string>((out string? f) => { f = "scene: x"; return null; }, _ => false, out var ptWhy) is null && ptWhy == "scene: x");
bool rethrown;
try { SchRegionMath.FallbackOnException<string>((out string? f) => throw new InvalidOperationException("intended 422"), e => e is InvalidOperationException, out _); rethrown = false; }
catch (InvalidOperationException) { rethrown = true; }
Check("sch_vector_intended_error_propagates", rethrown);
// F7: transform= on a parsed (non-text) element refuses the vector path; rotated text is allowed.
Check("sch_svg_transform_refused", SchRegionMath.SvgTransformProblem("<svg><g id = \"A\" transform=\"translate(10,0)\"><line x1=\"0\" y1=\"0\" x2=\"1\" y2=\"0\"/></g></svg>") is { } trWhy && trWhy.Contains("<g>")
    && SchRegionMath.SvgTransformProblem("<svg><rect x=\"0\" y=\"0\" width=\"9\" height=\"9\" transform=\"scale(2)\"/></svg>") is not null);
Check("sch_svg_transform_text_allowed", SchRegionMath.SvgTransformProblem(metafileBody) is null && SchRegionMath.SvgTransformProblem("<svg><text x=\"1\" y=\"2\" transform=\"rotate(90)\">R1</text></svg>") is null);
// Half-turn schematic text (SchSvgText): the native export writes 180-degree text as rotate(-180 x y), which draws
// upside down; Altium shows it right-reading in the same box. Shape copied from a real export (attribute spacing too).
const string halfTurn = "<g id = \"ABCDEFGH\" ><text  x = \"13972.49\" y=\"-95235\" font-size=\"1155px\" font-family=\"Times New Roman\" fill=\"#000000\" font-weight=\"bold\" transform= \"rotate(-180 13972.49 -95235)\" xml:space=\"preserve\">Power input</text>\n</g>";
var upright = SchSvgText.UprightHalfTurnText(halfTurn, out var turned);
Check("sch_svg_half_turn_text_upright", turned == 1 && !upright.Contains("rotate(") && upright.Contains("text-anchor=\"end\"")
    && upright.Contains("x = \"13972.49\"") && upright.Contains("y=\"" + (-95235 + 0.68 * 1155).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + "\"")
    && upright.Contains(">Power input</text>") && upright.Contains("font-size=\"1155px\""));
Check("sch_svg_half_turn_positive_180", SchSvgText.UprightHalfTurnText("<text x=\"10\" y=\"20\" font-size=\"100px\" transform=\"rotate(180 10 20)\">A</text>", out var pos) is var p180 && pos == 1 && p180.Contains("y=\"88\"") && p180.Contains("text-anchor=\"end\""));
Check("sch_svg_half_turn_anchor_flips", SchSvgText.UprightHalfTurnText("<text x=\"0\" y=\"0\" font-size=\"10\" text-anchor=\"end\" transform=\"rotate(-180 0 0)\">A</text>", out _).Contains("text-anchor=\"start\"")
    && SchSvgText.UprightHalfTurnText("<text x=\"0\" y=\"0\" font-size=\"10\" text-anchor=\"middle\" transform=\"rotate(-180 0 0)\">A</text>", out _).Contains("text-anchor=\"middle\""));
const string untouched = "<svg><text  x = \"1\" y=\"2\" font-size=\"809px\">Upright</text><text x=\"5\" y=\"6\" font-size=\"809px\" transform=\"rotate(-90 5 6)\">Vertical</text>"
    + "<text x=\"5\" y=\"6\" font-size=\"809px\" transform=\"rotate(-180 7 8)\">Other centre</text><text x=\"5\" y=\"6\" transform=\"rotate(-180 5 6)\">No size</text><rect x=\"0\" y=\"0\" transform=\"rotate(-180 0 0)\"/></svg>";
Check("sch_svg_half_turn_leaves_others", SchSvgText.UprightHalfTurnText(untouched, out var none) == untouched && none == 0);
Check("sch_svg_half_turn_counts_each", SchSvgText.UprightHalfTurnText(halfTurn + halfTurn, out var two).Split("text-anchor").Length == 3 && two == 2);
// Stack-layer lookup for writers (RoomActions.StackLayer): user-renamed stack (renamed-stack board shape), V6 names by id.
const int Plane2 = Plane1 + 1;
RenderLayerResolver.StackLayerRow[] renamed = [new(0, 0, "Top Paste", "other", null), new(1, Top, "L1 - Signal Top", "signal", null), new(2, 0, "Dielectric 1", "other", null),
    new(3, Plane1, "L2 - GND", "plane", 1), new(4, Plane2, "L3 - PWR", "plane", 2), new(5, Mid1, "L4 Inner", "signal", 1), new(6, Bottom, "L5 - Signal Bottom", "signal", null)];
RenderLayerResolver.StackLayerRow? Stack(string name, RenderLayerResolver.StackLayerRow[] rows) => RenderLayerResolver.StackLayer(name, rows, Top, Bottom);
Check("stack_renamed_top_by_v6_id", Stack("Top Layer", renamed)?.Name == "L1 - Signal Top" && Stack("TopLayer", renamed)?.LayerId == Top);
Check("stack_renamed_bottom_by_v6_id", Stack("bottom layer", renamed)?.Name == "L5 - Signal Bottom");
Check("stack_renamed_own_name_exact", Stack("l2 - gnd", renamed)?.LayerId == Plane1 && Stack("L5 - Signal Bottom", renamed)?.LayerId == Bottom);
Check("stack_renamed_own_name_spelling", Stack("L3-PWR", renamed)?.LayerId == Plane2);
Check("stack_v6_generic_names", Stack("Mid-Layer 1", renamed)?.Name == "L4 Inner" && Stack("Internal Plane 2", renamed)?.Name == "L3 - PWR" && Stack("Mid-Layer 2", renamed) is null);
Check("stack_unknown_is_null", Stack("L9", renamed) is null && Stack("Top Overlay", renamed) is null);
Check("stack_no_position_rule", Stack("L3", [new(0, Top, "L1", "signal", null), new(1, Mid1, "L3", "signal", 1), new(2, Mid1 + 1, "L2", "signal", 2), new(3, Bottom, "L4", "signal", null)])?.LayerId == Mid1);
Check("stack_board_name_beats_v6_name", Stack("Top Layer", [new(0, Bottom, "Top Layer", "signal", null), new(1, Top, "X", "signal", null)])?.LayerId == Bottom);
Check("stack_default_names_unchanged", Stack("Top Layer", [new(0, Top, "Top Layer", "signal", null), new(1, Bottom, "Bottom Layer", "signal", null)])?.Name == "Top Layer");
Check("stack_not_found_lists_copper_names", RenderLayerResolver.StackLayerNotFound("Top Layer", renamed) == "Top Layer (board copper layers: L1 - Signal Top, L2 - GND, L3 - PWR, L4 Inner, L5 - Signal Bottom)");
string Kind(int id) => RenderLayerResolver.StackKind(id, Top, Bottom, Mid1, Mid1 + 29, Plane1, Plane1 + 15);
Check("stack_kind_by_layer_id", Kind(Top) == "signal" && Kind(Bottom) == "signal" && Kind(Mid1 + 29) == "signal" && Kind(Plane1) == "plane" && Kind(Plane1 + 15) == "plane"
    && Kind(0) == "other" && Kind(Bottom + 1) == "other" && Kind(Plane1 + 16) == "other");
// RouteApplyGuard: DRC delta of a route write and the pours it repours.
{
    RouteApplyGuard.DrcRow R(string rule, string text) => new(rule, text);
    var b5 = new[] { R("Clearance", "A"), R("Clearance", "A"), R("Width", "W"), R("UnRouted", "Un-Routed Net Constraint: Net GND Between Pad U1-1 And Pad U2-3"), R("Hole", "H") };
    var same = RouteApplyGuard.Compare(b5, b5.Reverse().ToArray());
    Check("guard_drc_unchanged_5_to_5", same.Before == 5 && same.After == 5 && same.Added.Count == 0 && same.RemovedCount == 0 && !RouteApplyGuard.Refuses(same, 0));
    var unroutedMoved = RouteApplyGuard.Compare(b5, [R("Clearance", "A"), R("Clearance", "A"), R("Width", "W"), R("UnRouted", "Un-Routed Net Constraint: Net GND Between Track (1,2) And Pad U2-3"), R("Hole", "H")]);
    Check("guard_drc_unrouted_renamed_same_net_not_new", unroutedMoved.Added.Count == 0 && unroutedMoved.UnroutedBefore == 1 && unroutedMoved.UnroutedAfter == 1);
    var grew = RouteApplyGuard.Compare(b5, [.. b5, R("Clearance_Via_Inner", "V1"), R("Clearance_Via_Inner", "V2"), R("Clearance", "A")]);
    Check("guard_drc_new_rows_refuse", grew.Added.Count == 3 && grew.AddedByRule["Clearance_Via_Inner"] == 2 && grew.AddedByRule["Clearance"] == 1 && RouteApplyGuard.Refuses(grew, 0));
    Check("guard_drc_declared_rows_allowed", !RouteApplyGuard.Refuses(grew, 3) && RouteApplyGuard.Refuses(grew, 2));
    var fixedOne = RouteApplyGuard.Compare(b5, b5.Skip(1).ToArray());
    Check("guard_drc_removed_only_passes", fixedOne.Added.Count == 0 && fixedOne.RemovedCount == 1 && !RouteApplyGuard.Refuses(fixedOne, 0));
    var swapped = RouteApplyGuard.Compare(b5, [.. b5.Skip(1), R("Clearance", "B")]);
    Check("guard_drc_swap_counts_as_new", swapped.Added.Count == 1 && swapped.RemovedCount == 1 && RouteApplyGuard.Refuses(swapped, 0));
    Check("guard_drc_key_drops_unrouted_endpoints", RouteApplyGuard.Key(R("U", "Un-Routed Net Constraint: Net N$1 Between Pad A And Pad B")) == "U|unrouted|N$1");
    // B15: a run at its violation limit is a window; the delta must never pass as clean.
    RouteApplyGuard.DrcRow U(string net) => R("UnRouted", $"Un-Routed Net Constraint: Net {net} Between Pad X-1 And Pad Y-2");
    var b5plus = b5.Append(R("Clearance", "NEW")).ToArray();
    var below = RouteApplyGuard.Compare(new RouteApplyGuard.DrcRun(b5, 100000, false), new RouteApplyGuard.DrcRun(b5plus, 100000, false), new[] { "GND" });
    var plain = RouteApplyGuard.Compare(b5, b5plus);
    Check("guard_drc_below_limit_is_plain_delta", !below.Capped && below.ExcludedCount == 0 && below.Added.Count == 1 && plain.Added.Count == 1
        && below.Before == plain.Before && below.After == plain.After && RouteApplyGuard.Refuses(below, 0) && !RouteApplyGuard.Refuses(below, 1));
    var winBefore = new[] { U("N1"), U("N2"), R("Clearance", "A") };
    var winAfter = new[] { U("N3"), U("N4"), R("Clearance", "A") };
    var churn = RouteApplyGuard.Compare(new RouteApplyGuard.DrcRun(winBefore, 3, true), new RouteApplyGuard.DrcRun(winAfter, 3, true), new[] { "GND" });
    Check("guard_drc_at_limit_window_churn_excluded", churn.Capped && churn.Added.Count == 0 && churn.ExcludedCount == 2 && churn.Before == 3 && churn.After == 3);
    Check("guard_drc_at_limit_always_refused", RouteApplyGuard.Refuses(churn, 0) && RouteApplyGuard.Refuses(churn, 100));
    var planNet = RouteApplyGuard.Compare(new RouteApplyGuard.DrcRun(winBefore, 3, false), new RouteApplyGuard.DrcRun(new[] { U("GND"), U("N4"), R("Clearance", "A") }, 3, true), new[] { "gnd" });
    Check("guard_drc_at_limit_plan_net_unrouted_kept", planNet.Capped && planNet.Added.Count == 1 && planNet.Added[0].Text!.Contains("Net GND") && planNet.ExcludedCount == 1);
    var allNets = RouteApplyGuard.Compare(new RouteApplyGuard.DrcRun(winBefore, 3, true), new RouteApplyGuard.DrcRun(winAfter, 3, true), null);
    Check("guard_drc_at_limit_no_plan_nets_keeps_all", allNets.Capped && allNets.Added.Count == 2 && allNets.ExcludedCount == 0);

    var pours = new RouteApplyGuard.Pour[]
    {
        new(0, "GND", "L1", [0, 0, 1000, 1000]),        // same net, same layer, overlapping
        new(1, "VCC", "L1", [5000, 5000, 6000, 6000]),  // other net, same layer, far away
        new(2, "VCC", "L2", [0, 0, 1000, 1000]),        // other net, inner layer under the track
        new(3, "VCC", "L1", [1050, 0, 2000, 1000]),     // within the clearance margin
    };
    bool Same(string? a, string? b) => RenderLayerResolver.SameLayerName(a, b);
    var track = new RouteApplyGuard.Copper[] { new("GND", "L1", [100, 100, 1000, 200]) };
    Check("guard_repour_touched_layer_only", RouteApplyGuard.PoursToRepour(pours, track, 0, Same).SequenceEqual(new[] { 0 }));
    Check("guard_repour_margin_included", RouteApplyGuard.PoursToRepour(pours, track, 100, Same).SequenceEqual(new[] { 0, 3 }));
    var via = new RouteApplyGuard.Copper[] { new("GND", "Multi-Layer", [400, 400, 600, 600]) };
    Check("guard_repour_via_all_layers", RouteApplyGuard.PoursToRepour(pours, via, 0, Same).SequenceEqual(new[] { 0, 2 }));
    Check("guard_repour_nothing_touched_empty", RouteApplyGuard.PoursToRepour(pours, [new("GND", "L4", [0, 0, 1000, 1000])], 0, Same).Length == 0);
    // COPPER-MAP2 (B26): an accepted {rule, object} entry counts a row whose primitive is that component (or is owned by
    // it) even when the descriptor names no designator (live Top/X1: "Room Definition Between Component on TopLayer ...").
    const string RoomText = "Room Definition Between Component on TopLayer And Rule on TopLayer";
    RouteApplyGuard.DrcRow Room(string component) => new("Top", RoomText, [new("component", null, [26, 8, 31, 12], component)]);
    (string, string)[] topX1 = [("Top", "X1")];
    Check("guard_accepted_room_row_by_component", RouteApplyGuard.CountAccepted([Room("X1"), Room("U1")], topX1).SequenceEqual(new[] { 1 }));
    Check("guard_accepted_unrelated_row_unmatched", RouteApplyGuard.CountAccepted([Room("U1"), new("Top", RoomText)], topX1).SequenceEqual(new[] { 0 }));
    Check("guard_accepted_owner_component_and_text", RouteApplyGuard.CountAccepted(
        [new("Clearance", "Between Track on TopLayer And Pad on TopLayer", [new("track", "GND", null), new("pad", "LED_R", null, "X1")]),
         new("Clearance", "Between Pad X1-4 And Track"), new("Clearance", "Between Pad U2-1 And Track")],
        [("Clearance", "X1"), ("Clearance", "*"), ("Width", "X1")]).SequenceEqual(new[] { 2, 3, 0 }));
    Check("guard_accepted_object_rule", RouteApplyGuard.AcceptedObjectMatches("X1", RoomText, ["X1"]) && !RouteApplyGuard.AcceptedObjectMatches("X1", RoomText, ["U1"])
        && RouteApplyGuard.AcceptedObjectMatches("*", "", []) && RouteApplyGuard.AcceptedObjectMatches("X1", "Pad X1-4", []));
    // BATCHA R3: exact match; an entry for R1 never matches R10 (component or descriptor token).
    Check("guard_accepted_exact_component", !RouteApplyGuard.AcceptedObjectMatches("R1", "Clearance between Pad R10-1 and Pad C2-1", ["R10", "C2"])
        && !RouteApplyGuard.AcceptedObjectMatches("R1", "Clearance between Pad R10-1 and Pad C2-1", [])
        && !RouteApplyGuard.AcceptedObjectMatches("C2", "Clearance between Pad R1-1 and Pad C2-1", ["R1"])
        && RouteApplyGuard.AcceptedObjectMatches("R1", "Clearance between Pad R1-1 and Track", [])
        && RouteApplyGuard.AcceptedObjectMatches("Clearance between Pad R10-1", "Clearance between Pad R10-1", ["R10"]));
    // Stitching / via fence: a grid of through vias in one region repours the pours there on every layer, never the
    // far pour; a removed via (re-plan delete) touches its pours too, so the void it leaves is refilled.
    var stitchGrid = Enumerable.Range(0, 4).Select(i => new RouteApplyGuard.Copper("GND", "Multi-Layer", [100 + i * 200, 100, 200 + i * 200, 200])).ToArray();
    Check("guard_repour_stitch_grid_region_only", RouteApplyGuard.PoursToRepour(pours, stitchGrid, 0, Same).SequenceEqual(new[] { 0, 2 })
        && RouteApplyGuard.PoursToRepour(pours, stitchGrid, 400, Same).SequenceEqual(new[] { 0, 2, 3 }));
    Check("guard_repour_removed_via_counts", RouteApplyGuard.PoursToRepour(pours, [new("GND", "Multi-Layer", [5400, 5400, 5600, 5600])], 0, Same).SequenceEqual(new[] { 1 }));
    // Repoured DRC baseline: the copper a route spec writes is known before the write, so the baseline repours the same
    // pours the write will (a stale pour's rows then land in the baseline, not in the write's delta).
    JsonElement Props(string json) => JsonDocument.Parse(json).RootElement;
    var plannedVia = RouteApplyGuard.PlannedCopper("via", Props("{\"net_name\":\"GND\",\"at_nm\":[500,500],\"diameter_nm\":200}"));
    Check("guard_planned_via_multilayer_box", plannedVia is { Layer: "Multi-Layer" } && plannedVia.Box.SequenceEqual(new long[] { 400, 400, 600, 600 }));
    Check("guard_planned_via_repours_like_written", plannedVia is not null && RouteApplyGuard.PoursToRepour(pours, [plannedVia], 0, Same).SequenceEqual(RouteApplyGuard.PoursToRepour(pours, via, 0, Same)));
    var plannedTrack = RouteApplyGuard.PlannedCopper("track", Props("{\"layer\":\"L1\",\"start_nm\":[1000,200],\"end_nm\":[100,100],\"width_nm\":100}"));
    Check("guard_planned_track_box", plannedTrack is { Layer: "L1" } && plannedTrack.Box.SequenceEqual(new long[] { 50, 50, 1050, 250 }));
    var plannedArc = RouteApplyGuard.PlannedCopper("arc", Props("{\"layer\":\"L2\",\"center_nm\":[0,0],\"radius_nm\":100,\"line_width_nm\":20}"));
    Check("guard_planned_arc_full_circle", plannedArc is { Layer: "L2" } && plannedArc.Box.SequenceEqual(new long[] { -110, -110, 110, 110 }));
    Check("guard_planned_unknown_or_incomplete_null", RouteApplyGuard.PlannedCopper("fill", Props("{}")) is null
        && RouteApplyGuard.PlannedCopper("via", Props("{\"at_nm\":[1,2]}")) is null && RouteApplyGuard.PlannedCopper("via", default) is null);
    // Stale-pour rule: rows the baseline repour adds refuse the write (coded, rolled back) unless the caller opted in.
    Check("guard_stale_pour_refusal_names_count", RouteApplyGuard.StalePourRefusal(177, false) is { } refusal && refusal.Contains("177 DRC row(s)") && refusal.Contains("allow_stale_pour_rows=true"));
    Check("guard_stale_pour_opt_in_or_none_passes", RouteApplyGuard.StalePourRefusal(177, true) is null && RouteApplyGuard.StalePourRefusal(0, false) is null);
}
Console.WriteLine(JsonSerializer.Serialize(new { passed }));
