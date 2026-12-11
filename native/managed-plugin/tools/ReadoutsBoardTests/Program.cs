using System.Text.Json.Nodes;
using Etch.ProviderData;

// Table test for ReadoutsBoardCore (pcb.readouts.inspect board section, H243 RO-BOARD). Prints the passed case names as
// JSON; any failure throws (non-zero exit).
var passed = new List<string>();
void Check(string name, bool result) { if (!result) throw new Exception("FAILED: " + name); passed.Add(name); }

JsonObject Totals(int pads = 59, int vias = 27, int comps = 12, int nets = 9, int unrouted = 3) => new()
{
    ["pad_count"] = pads, ["via_count"] = vias, ["component_count"] = comps, ["net_count"] = nets,
    ["unrouted_connection_count"] = unrouted
};
JsonObject Holes() => new()
{
    ["plated_through_hole_count"] = 40, ["plated_through_hole_present"] = true, ["min_plated_through_hole_diameter_coord"] = 118_110,
    ["non_plated_through_hole_count"] = 4, ["non_plated_through_hole_present"] = true, ["min_non_plated_through_hole_diameter_coord"] = 393_701,
    ["mechanical_drill_hole_count"] = 44, ["mechanical_drill_present"] = true, ["min_mechanical_drill_diameter_coord"] = 118_110,
    ["laser_drill_hole_count"] = 0, ["laser_drill_present"] = false, ["min_laser_drill_diameter_coord"] = 0,
};
JsonObject Polygon(string name, JsonNode? area) => new() { ["name"] = name, ["unique_id"] = "U" + name, ["layer"] = "Top Layer", ["net"] = "GND", ["area_native"] = area };
JsonObject Build(JsonObject? totals = null, JsonObject? holes = null, params JsonObject[] polygons) =>
    ReadoutsBoardCore.Build(new JsonObject
    {
        ["totals"] = totals ?? Totals(), ["holes"] = holes ?? Holes(),
        ["polygons"] = new JsonArray(polygons.Select(p => (JsonNode)p).ToArray())
    });
JsonObject Parse(JsonObject o) => JsonNode.Parse(o.ToJsonString())!.AsObject();   // the plugin -> core hop is JSON
bool Has(JsonObject row, string key) => row.ContainsKey(key);

// 1. Totals pass through as native ints; a real 0 stays 0 without a reason.
{
    var t = Build(Parse(Totals(unrouted: 0)))["totals"]!.AsObject();
    Check("totals_pass_through", t["pad_count"]!.GetValue<int>() == 59 && t["via_count"]!.GetValue<int>() == 27
        && t["component_count"]!.GetValue<int>() == 12 && t["net_count"]!.GetValue<int>() == 9);
    Check("native_zero_count_is_a_reading", t["unrouted_connection_count"]!.GetValue<int>() == 0 && !Has(t, "unrouted_connection_count_reason"));
}
// 2. A failed / missing / negative read is null + reason, never 0.
{
    var raw = Totals();
    raw.Remove("via_count");
    raw["via_count_error"] = "COMException 0x80004005";
    raw.Remove("net_count");
    raw["pad_count"] = -1;
    var out_ = Build(raw);
    var t = out_["totals"]!.AsObject();
    Check("failed_count_null_with_reason", t["via_count"] is null && ((string)t["via_count_reason"]!).Contains("COMException"));
    Check("missing_count_not_read", t["net_count"] is null && (string)t["net_count_reason"]! == "not read");
    Check("negative_count_null", t["pad_count"] is null && ((string)t["pad_count_reason"]!).Contains("negative"));
    Check("histogram_counts_reasons", out_["unavailable_fields"]!["via_count"]!.GetValue<int>() == 1
        && out_["unavailable_fields"]!["pad_count"]!.GetValue<int>() == 1 && out_["unavailable_fields"]!["component_count"] is null);
}
// 3. Holes: counts, coord -> nm/mm, no-hole kinds give null diameters with a reason, min drill = smaller native minimum.
{
    var h = Build(holes: Parse(Holes()))["holes"]!.AsObject();
    Check("hole_counts", h["plated_through_hole_count"]!.GetValue<int>() == 40 && h["non_plated_through_hole_count"]!.GetValue<int>() == 4
        && h["laser_drill_hole_count"]!.GetValue<int>() == 0 && h["laser_drill_present"]!.GetValue<bool>() == false);
    // 118110 coord x 2.54 = 299999.4 -> 299999 nm
    Check("diameter_nm_mm", h["min_plated_through_hole_diameter_nm"]!.GetValue<long>() == 299_999
        && h["min_plated_through_hole_diameter_mm"]!.GetValue<double>() == 0.299999
        && h["min_non_plated_through_hole_diameter_nm"]!.GetValue<long>() == 1_000_001);
    Check("absent_kind_diameter_null", h["min_laser_drill_diameter_nm"] is null && h["min_laser_drill_diameter_mm"] is null
        && (string)h["min_laser_drill_diameter_reason"]! == "no such holes on the board");
    Check("min_drill_from_mechanical", h["min_drill_nm"]!.GetValue<long>() == 299_999 && (string)h["min_drill_from"]! == "mechanical"
        && !Has(h, "min_drill_reason"));
}
// 4. Laser smaller than mechanical wins; zero diameter with holes present is null + reason.
{
    var raw = Holes();
    raw["laser_drill_hole_count"] = 8; raw["laser_drill_present"] = true; raw["min_laser_drill_diameter_coord"] = 39_370;
    raw["min_non_plated_through_hole_diameter_coord"] = 0;
    var h = Build(holes: raw)["holes"]!.AsObject();
    Check("min_drill_from_laser", h["min_drill_nm"]!.GetValue<long>() == 100_000 && (string)h["min_drill_from"]! == "laser"
        && h["min_drill_mm"]!.GetValue<double>() == 0.1);
    Check("zero_diameter_with_holes_null", h["min_non_plated_through_hole_diameter_nm"] is null
        && ((string)h["min_non_plated_through_hole_diameter_reason"]!).StartsWith("altium-zero-with-holes"));
}
// 5. Provider unavailable: every hole field null with the provider reason; min drill null with reason; totals untouched.
{
    var out_ = Build(holes: new JsonObject { ["provider_error"] = "board does not expose IPCB_ManufacturingInfoProvider" });
    var h = out_["holes"]!.AsObject();
    var nulls = ReadoutsBoardCore.HoleKinds.All(k => h[k.Count] is null && h[k.Present] is null && h[k.MinDiameter + "_nm"] is null
        && ((string)h[k.Count + "_reason"]!).StartsWith("manufacturing info unavailable: board does not expose"));
    Check("provider_error_nulls_all_holes", nulls);
    Check("provider_error_min_drill_null", h["min_drill_nm"] is null && h["min_drill_from"] is null && Has(h, "min_drill_reason"));
    Check("provider_error_totals_kept", out_["totals"]!["pad_count"]!.GetValue<int>() == 59);
    Check("provider_error_histogram", out_["unavailable_fields"]!["plated_through_hole_count"]!.GetValue<int>() == 1
        && out_["unavailable_fields"]!["min_drill"]!.GetValue<int>() == 1);
}
// 6. Per-field hole read failure stays per field.
{
    var raw = Holes();
    raw.Remove("plated_through_hole_count");
    raw["plated_through_hole_count_error"] = "InvalidCastException";
    var h = Build(holes: raw)["holes"]!.AsObject();
    Check("hole_field_error_local", h["plated_through_hole_count"] is null && ((string)h["plated_through_hole_count_reason"]!).Contains("InvalidCast")
        && h["non_plated_through_hole_count"]!.GetValue<int>() == 4);
}
// 7. Polygon area: internal^2 -> mm2; zero, negative, non-finite, failed and missing reads are null + reason.
{
    // 1 mm^2 = (1e6 nm / 2.54)^2 coord^2 = 155000310000.62 internal^2
    var out_ = Build(null, null,
        Polygon("P1", 155_000_310_000.62), Polygon("P0", 0.0), Polygon("PN", -5.0), Polygon("PI", "Infinity"),
        new JsonObject { ["name"] = "PE", ["area_error"] = "COMException" }, new JsonObject { ["name"] = "PM" });
    var rows = out_["polygons"]!.AsArray().Select(r => r!.AsObject()).ToDictionary(r => (string)r["name"]!);
    Check("polygon_area_mm2", rows["P1"]["outline_area_mm2"]!.GetValue<double>() == 1.0 && !Has(rows["P1"], "outline_area_reason")
        && (string)rows["P1"]["layer"]! == "Top Layer" && (string)rows["P1"]["net"]! == "GND" && (string)rows["P1"]["unique_id"]! == "UP1");
    Check("polygon_zero_area_null", rows["P0"]["outline_area_mm2"] is null && ((string)rows["P0"]["outline_area_reason"]!).StartsWith("altium-zero-area"));
    Check("polygon_negative_null", rows["PN"]["outline_area_mm2"] is null && ((string)rows["PN"]["outline_area_reason"]!).Contains("negative"));
    Check("polygon_non_finite_null", rows["PI"]["outline_area_mm2"] is null && rows["PI"]["area_native"] is null && (string)rows["PI"]["outline_area_reason"]! == "native value not finite");
    Check("polygon_failed_read", rows["PE"]["outline_area_mm2"] is null && ((string)rows["PE"]["outline_area_reason"]!).Contains("COMException"));
    Check("polygon_missing_read", rows["PM"]["outline_area_mm2"] is null && (string)rows["PM"]["outline_area_reason"]! == "not read");
    Check("polygon_count_and_histogram", out_["polygon_count"]!.GetValue<int>() == 6 && out_["unavailable_fields"]!["outline_area"]!.GetValue<int>() == 5);
}
// 8. Reply envelope: schema, version and a native source for every value group.
{
    var out_ = Build();
    var sources = out_["sources"]!.AsObject();
    Check("envelope", (string)out_["schema"]! == "org.etch.pcb-readouts-board" && (string)out_["version"]! == "0.1.0"
        && out_["unavailable_fields"]!.AsObject().Count == 1 && out_["unavailable_fields"]!["min_laser_drill_diameter"]!.GetValue<int>() == 1);
    Check("sources_named", ReadoutsBoardCore.TotalFields.All(sources.ContainsKey) && sources.ContainsKey("holes")
        && sources.ContainsKey("polygon_area") && sources.ContainsKey("min_drill"));
}
// 9. Empty spec: every total and hole field is null + "not read", nothing is zero.
{
    var out_ = ReadoutsBoardCore.Build(new JsonObject());
    var t = out_["totals"]!.AsObject();
    var h = out_["holes"]!.AsObject();
    Check("empty_spec_no_zero", ReadoutsBoardCore.TotalFields.All(f => t[f] is null && (string)t[f + "_reason"]! == "not read")
        && ReadoutsBoardCore.HoleKinds.All(k => h[k.Count] is null && h[k.MinDiameter + "_nm"] is null)
        && out_["polygon_count"]!.GetValue<int>() == 0);
}

Console.WriteLine(new JsonObject { ["passed"] = new JsonArray(passed.Select(p => (JsonNode)p).ToArray()) }.ToJsonString());
