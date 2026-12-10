"""etch spatial queries over a synthetic pcb.copper.inspect 1.5.0 result (hand-checkable numbers, no host)."""
from __future__ import annotations

import copy
import json
import math

import pytest

from etch_for_altium import etch_cli, etch_spatial as sp

STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "L2-GND", "kind": "signal"}, {"name": "L3", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]
ALL = ["pads", "vias", "outline", "polygons", "regions", "fills", "tracks", "arcs", "components"]


def pad(designator, pin, net, x, y, size=(0.5, 0.5), shape="rectangular", layers=("Top Layer",)):
    return {"designator": designator, "pin": pin, "net": net, "x_mm": x, "y_mm": y, "rotation_deg": 0.0, "shape": shape, "size_mm": list(size),
            "offset_mm": [0.0, 0.0], "layers": list(layers), "side": "top"}


def track(uid, net, layer, start, end, width=0.2):
    return {"kind": "track", "copper": True, "unique_id": uid, "net": net, "layer": layer, "width_mm": width, "start_mm": list(start), "end_mm": list(end),
            "length_mm": math.dist(start, end)}


def square(x1, y1, x2, y2):
    return [{"hole": False, "points_mm": [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]}]


def geometry():
    return {"schema": "org.etch.pcb-copper", "version": "1.5.0", "units": "mm", "frame": "board", "native_sha256": "sha256:abc",
            "filter": {"include": ALL, "limit": 200000}, "layer_stack": copy.deepcopy(STACK), "truncated": False, "truncated_kinds": [], "counts": {}, "unavailable_fields": {},
            "components": [{"designator": "U1", "layer": "Top Layer", "bounds_mm": [0, 0, 4, 4]}],
            "pads": [pad("U1", "1", "A", 1, 1), pad("U1", "2", "B", 3, 1),
                     pad("C1", "1", "N", 10, 0, (0.6, 0.6), "round"), pad("U2", "1", "N", 13, 5)],
            "vias": [],
            "tracks": [track("T1", "SPI", "L2-GND", (-2, 2), (6, 2)), track("T2", "A", "L2-GND", (1, 3), (2, 3)),
                       track("T3", "SW", "L2-GND", (0, 2.5), (3, 2.5)),
                       track("N1", "N", "Top Layer", (10, 0), (10, 5)), track("N2", "N", "Top Layer", (10, 5), (13, 5)),
                       track("P1", "DP", "Top Layer", (0, 10), (10, 10)), track("M1", "DM", "Top Layer", (0, 10.3), (10, 10.3))],
            "arcs": [],
            "polygons": [{"name": "GNDPOUR", "net": "GND", "layer": "L2-GND", "pour_state": "poured", "child_counts": {"tracks": 0, "arcs": 0},
                          "pieces": [{"contours": square(-1, -1, 5, 1.5)}]}],
            "regions": [], "fills": []}


def test_under_finds_foreign_tracks_length_and_pour_coverage():
    value = sp.under(geometry(), ["U1"], "L2")
    rows = {row["net"]: row for row in value["nets"]}
    assert value["layers_considered"] == ["L2-GND"] and value["status"] == "complete"
    assert rows["SPI"]["track_length_in_area_mm"] == 4.0 and not rows["SPI"]["own_part_net"]
    assert rows["A"]["own_part_net"] and rows["SW"]["track_length_in_area_mm"] == 3.0
    assert value["foreign_track_nets"] == ["SPI", "SW"]
    assert rows["GND"]["kinds"] == {"pour": 1} and abs(rows["GND"]["area_coverage_percent"] - 37.5) < 0.1  # 4 x 1.5 of 4 x 4
    margin = sp.under(geometry(), ["U1"], "L2", margin=1.0)
    assert {r["net"]: r for r in margin["nets"]}["SPI"]["track_length_in_area_mm"] == 6.0


def test_near_gap_location_parallel_length_and_clearance_agree():
    value = sp.near(geometry(), "SPI", 0.5)
    rows = {(r["layer"], r["net"]): r for r in value["neighbours"]}
    sw = rows[("L2-GND", "SW")]
    assert sw["min_gap_mm"] == 0.3 and 3.9 <= sw["parallel_length_mm"] <= 4.05
    assert rows[("L2-GND", "GND")]["min_gap_mm"] == 0.4  # pour edge y=1.5, track edge y=1.9
    assert ("L2-GND", "A") not in rows or rows[("L2-GND", "A")]["min_gap_mm"] <= 0.5
    clear = sp.clearance(geometry(), "SPI", "SW,X*")
    assert clear["from_nets"] == ["SPI"] and clear["to_nets"] == ["SW"]
    assert {r["layer"]: r for r in clear["per_layer"]}["L2-GND"]["min_gap_mm"] == 0.3
    with pytest.raises(sp.SpatialError):
        sp.clearance(geometry(), "SPI", "SP*")


def test_net_summary_and_distance_routed_over_tracks():
    summary = sp.net_summary(geometry(), "N")
    assert summary["total_track_length_mm"] == 8.0 and summary["pads"] == ["C1.1", "U2.1"]
    assert summary["per_layer"][0]["width_mm"] == [0.2, 0.2]
    gnd = sp.net_summary(geometry(), "GND")
    assert gnd["per_layer"][0]["pour_area_mm2"] == 15.0 and gnd["per_layer"][0]["pour_share_percent"] == 100.0
    value = sp.distance(geometry(), "C1.1", "U2.1")
    assert value["straight_mm"] == round(math.hypot(3, 5), 3) and value["routed_mm"] == 8.0
    other = sp.distance(geometry(), "U1.1", "U1.2")
    assert other["routed_mm"] is None and "different nets" in other["routed_note"]


def test_pair_coupling_and_loop_area():
    value = sp.pair(geometry(), "DP", "DM", coupled_within=0.2)
    assert abs(value["coupled_length_mm"] - 10.0) < 0.06 and value["gap_mm"]["min"] == 0.1
    assert abs(value["loop_area_mm2"] - 3.0) < 0.05


def test_reference_reports_gap_when_no_area_copper_adjacent():
    value = sp.reference(geometry(), "N", "GND")
    rows = {r["reference_layer"]: r for r in value["per_layer"]}
    assert rows["L2-GND"]["share_percent"] == {"<none>": 100.0} and value["interruptions_total"] >= 1


def test_indeterminate_when_geometry_could_hide_copper():
    partial = geometry()
    partial["filter"]["include"] = ["pads", "vias", "outline", "polygons", "regions", "fills", "components"]
    assert sp.under(partial, ["U1"], "L2")["status"] == "indeterminate"
    filtered = geometry()
    filtered["filter"]["nets"] = ["SPI"]
    assert any("nets filter" in r for r in sp.near(filtered, "SPI", 0.5)["indeterminate_reasons"])
    hatched = geometry()
    hatched["polygons"][0]["child_counts"]["tracks"] = 12
    assert any("hatched" in r for r in sp.under(hatched, ["U1"], "L2")["indeterminate_reasons"])
    plane = geometry()
    plane["layer_stack"][2]["kind"] = "plane"
    assert any("plane layer" in r for r in sp.reference(plane, "SPI", "GND")["indeterminate_reasons"])
    old = geometry()
    old["version"] = "1.4.0"
    with pytest.raises(sp.SpatialError):
        sp.check_geometry(old)


def test_cli_runs_from_saved_json_without_host(tmp_path, capsys):
    path = tmp_path / "geometry.json"
    path.write_text(json.dumps({"result": geometry()}), encoding="utf-8")
    assert etch_cli.main(["pcb", "under", str(path), "--part", "U1", "--layer", "L2", "--json"]) == 0
    value = json.loads(capsys.readouterr().out)
    assert value["geometry"]["source"] == "saved" and "SPI" in value["foreign_track_nets"]
    assert etch_cli.main(["pcb", "gaps", str(path), "--net", "SPI", "--within", "0.5mm"]) == 0
    assert "SW" in capsys.readouterr().out
    assert etch_cli.main(["pcb", "distance", str(path), "--from", "C1.1", "--to", "U2.9"]) == 2


def test_cache_key_changes_with_file_and_build():
    assert sp.geometry_cache_key("a", "b") != sp.geometry_cache_key("a", "c") != sp.geometry_cache_key("x", "c")
    assert copy.deepcopy(sp.GEOMETRY_INCLUDE)[-1] == "components"


def via(uid, net, x, y, layers=("Top Layer", "L2-GND"), d=0.2):
    return {"unique_id": uid, "net": net, "x_mm": x, "y_mm": y, "diameter_mm": d, "layers": list(layers)}


def poly(name, net, layer, box):
    return {"name": name, "net": net, "layer": layer, "pour_state": "poured", "child_counts": {"tracks": 0, "arcs": 0}, "pieces": [{"contours": square(*box)}]}


def bare():
    g = geometry()
    g.update({"pads": [], "vias": [], "tracks": [], "polygons": [], "components": []})
    return g


# --- group 1: silent-wrong fixes (review U9 findings 1-5), hand-computed values

def test_plan_view_near_and_under_see_a_pour_that_contains_them():
    g = geometry()
    g["polygons"].append(poly("VBIG", "GND", "L2-GND", (8, -2, 12, 7)))  # under N1 (x=10, y 0..5) and N2 up to x=12
    rows = {(r["layer"], r["other_layer"], r["net"]): r for r in sp.near(g, "N", 0.5, plan_view=True)["neighbours"]}
    gnd = rows[("Top Layer", "L2-GND", "GND")]
    # N1 5 mm inside + N2 from x=10 to the pour edge 12 plus 0.6 mm (edge 0.1 half width + 0.5) = 5 + 2.6
    assert gnd["min_gap_mm"] == 0.0 and 7.55 <= gnd["parallel_length_mm"] <= 7.65
    g["polygons"].append(poly("L3BIG", "GND", "L3", (-5, -5, 9, 9)))
    row = {r["net"]: r for r in sp.under(g, ["U1"], "L3")["nets"]}["GND"]
    assert row["area_coverage_percent"] == 100.0 and row["kinds"] == {"pour": 1}


def test_same_layer_pour_containing_a_track_is_a_short_in_near():
    g = geometry()
    g["polygons"].append(poly("TOPGND", "GND", "Top Layer", (9, 1, 11, 4)))  # contains part of N1
    rows = {r["net"]: r for r in sp.near(g, "N", 0.2)["neighbours"]}
    assert rows["GND"]["min_gap_mm"] == 0.0 and abs(rows["GND"]["parallel_length_mm"] - 3.6) < 0.06  # y 0.7..4.3 within 0.2


def test_clearance_is_the_true_minimum_beyond_the_first_search_ring():
    g = bare()
    g["vias"] = [via("A", "X", 0, 0, ("Top Layer",)), via("B", "Y", 1.9, 1.9, ("Top Layer",)), via("C", "Y", 2.3, 0, ("Top Layer",))]
    row = {r["layer"]: r for r in sp.clearance(g, "X", "Y")["per_layer"]}["Top Layer"]
    assert row["min_gap_mm"] == 2.1 and "via C" in row["to"]  # not 2.487 (B, found first)


def test_distance_joins_vias_only_by_id_or_exact_position():
    g = bare()
    g["pads"] = [pad("J1", "1", "S", 0, 0), pad("J2", "1", "S", 110, 0)]
    g["vias"] = [via(None, "S", 30, 0), via(None, "S", 80, 0)]
    g["tracks"] = [track("t1", "S", "Top Layer", (0, 0), (30, 0)), track("t2", "S", "L2-GND", (30, 0), (80, 0)), track("t3", "S", "Top Layer", (80, 0), (110, 0))]
    value = sp.distance(g, "J1.1", "J2.1")
    assert value["routed_mm"] == 110.0 and value["path"]["vias"] >= 1


def test_unverified_or_mismatched_fetch_is_indeterminate_and_not_cached(tmp_path, monkeypatch):
    from etch_for_altium import etch_daily, etch_ops
    assert sp.provenance_problems({"read_only_unchanged": True, "native_sha256": "sha256:ABC"}, "abc") == []
    assert len(sp.provenance_problems({"read_only_unchanged": "unverified_document_already_modified", "native_sha256": "sha256:abd"}, "abc")) == 2

    class Settings:
        state_dir = tmp_path

    class Stager:
        def __init__(self, *_a):
            pass

        def remote_sha256(self, _p):
            return "abc"

    fetched = {"value": geometry()}
    monkeypatch.setattr(etch_daily, "load_settings", lambda: Settings())
    monkeypatch.setattr(etch_daily, "Stager", Stager)
    monkeypatch.setattr(etch_daily, "is_local_file", lambda _s: False)
    monkeypatch.setattr(etch_ops, "host_build_id", lambda _h: "b1")
    monkeypatch.setattr(sp, "fetch_geometry", lambda _b, _n: copy.deepcopy(fetched["value"]))

    class Bridge:
        def health(self):
            return {}

    fetched["value"]["read_only_unchanged"] = "unverified_document_already_modified"
    fetched["value"]["native_sha256"] = "sha256:abc"
    result, prov = sp.load_geometry("C:/x/b.PcbDoc", bridge_factory=Bridge)
    assert prov["path"] is None and not list(tmp_path.rglob("*.json"))
    assert sp.near(result, "SPI", 0.5)["status"] == "indeterminate"
    fetched["value"]["read_only_unchanged"] = True
    result, prov = sp.load_geometry("C:/x/b.PcbDoc", bridge_factory=Bridge)
    assert prov["path"] and len(list(tmp_path.rglob("*.json"))) == 1 and sp.near(result, "SPI", 0.5)["status"] == "complete"


def test_reference_counts_non_reference_copper_as_interruption():
    g = geometry()
    g["polygons"].append(poly("VCC", "VCC", "L2-GND", (8, -2, 12, 7)))
    value = sp.reference(g, "N", "GND")
    row = {r["reference_layer"]: r for r in value["per_layer"]}["L2-GND"]
    assert row["share_percent"] == {"VCC": 87.5, "<none>": 12.5} and value["interruptions_total"] == 2  # N1 0..5 + N2 10..12 of 8 mm
    assert sp.reference(g, "N", "VCC")["interruptions_total"] == 1  # only N2 beyond x=12
    with pytest.raises(sp.SpatialError):
        sp.reference(g, "N", "")


# --- group 2: exit codes, validation, considered layers

def test_cli_exit_codes_and_kind_validation(tmp_path, capsys):
    path = tmp_path / "g.json"
    truncated = geometry()
    truncated["truncated_kinds"] = ["tracks"]
    path.write_text(json.dumps({"result": truncated}), encoding="utf-8")
    assert etch_cli.main(["pcb", "gaps", str(path), "--net", "SPI", "--within", "0.5mm"]) == 3
    assert etch_cli.main(["pcb", "gaps", str(path), "--net", "SPI", "--within", "0.5mm", "--kinds", "tracks"]) == 2
    with pytest.raises(sp.SpatialError):
        sp.near(geometry(), "SPI", 0.5, kinds={"track", "poly"})
    capsys.readouterr()


def test_pair_and_distance_consider_only_the_nets_layers():
    g = geometry()
    g["layer_stack"][2]["kind"] = "plane"
    value = sp.pair(g, "DP", "DM", coupled_within=0.2)
    assert value["layers_considered"] == ["Top Layer"] and value["status"] == "complete"
    assert sp.distance(g, "C1.1", "U2.1")["status"] == "complete"


# --- group 3: bbox-approximated pads, regions vs pours, pad-extent boxes, distance through area copper

def test_custom_pad_deciding_a_minimum_is_indeterminate_and_named():
    g = geometry()
    g["pads"].append(pad("Q1", "1", "Q", 11, 2, (0.6, 0.6), "custom"))  # gap to N1 (x=10, half 0.1) = 11 - 0.3 - 10.1 = 0.6
    clear = sp.clearance(g, "N", "Q")
    assert {r["layer"]: r for r in clear["per_layer"]}["Top Layer"]["min_gap_mm"] == 0.6
    assert clear["status"] == "indeterminate" and any("Q1.1" in r for r in clear["indeterminate_reasons"])
    near = sp.near(g, "N", 1.0)
    assert near["status"] == "indeterminate" and any("Q1.1" in r for r in near["indeterminate_reasons"])
    g["pads"][-1]["shape"] = "rounded-rectangular"
    clear = sp.clearance(g, "N", "Q")
    assert clear["status"] == "complete", clear["indeterminate_reasons"]
    assert any("Q1.1" in w and "lower bound" in w for w in clear["warnings"])


def test_net_summary_splits_regions_from_pours():
    g = geometry()
    g["regions"] = [{"kind": "region", "copper": True, "unique_id": "R1", "net": "GND", "layer": "L2-GND", "contours": square(20, 20, 22, 21)}]
    row = sp.net_summary(g, "GND")["per_layer"][0]
    assert (row["pour_pieces"], row["pour_area_mm2"], row["regions"], row["region_area_mm2"]) == (1, 15.0, 1, 2.0)
    assert row["pour_share_percent"] == round(100 * 15 / 17, 1)


def test_part_box_fallback_uses_rotated_pad_outline():
    g = geometry()
    g["pads"][-1].update({"size_mm": [2.0, 0.5], "rotation_deg": 90.0})  # U2.1 at (13, 5), no component row
    box, source = sp.part_box(g, "U2")
    assert [round(v, 6) for v in box] == [12.75, 4.0, 13.25, 6.0] and "rotated" in source


def test_distance_through_area_copper_is_indeterminate():
    g = bare()
    g["pads"] = [pad("P1", "1", "W", 0, 20), pad("P2", "1", "W", 10, 20)]
    g["regions"] = [{"kind": "region", "copper": True, "unique_id": "RW", "net": "W", "layer": "Top Layer", "contours": square(-1, 19, 11, 21)}]
    value = sp.distance(g, "P1.1", "P2.1")
    # N4: the crossing inside the region is charged its straight line (never 0): routed >= straight, flagged as a lower bound
    assert value["routed_mm"] == pytest.approx(10.0) and value["routed_mm"] >= value["straight_mm"]
    assert value["status"] == "indeterminate" and value["routed_lower_bound"] and any("lower bound" in r for r in value["indeterminate_reasons"])


def _plane_geom_d1(long_track):
    g = geometry()
    g["pads"], g["tracks"], g["polygons"], g["vias"] = [], [], [], []
    g["layer_stack"][1]["kind"] = "plane"
    g["pads"] = [pad("J1", "1", "GND", 0, 0), pad("J2", "1", "GND", 50, 0)]
    g["vias"] = [{"unique_id": "V1", "net": "GND", "x_mm": 1, "y_mm": 0, "diameter_mm": 0.4, "layers": ["Top Layer", "Bottom Layer"]},
                 {"unique_id": "V2", "net": "GND", "x_mm": 49, "y_mm": 0, "diameter_mm": 0.4, "layers": ["Top Layer", "Bottom Layer"]}]
    g["tracks"] = [track("a", "GND", "Top Layer", (0, 0), (1, 0)), track("b", "GND", "Top Layer", (49, 0), (50, 0))]
    if long_track:
        g["tracks"] += [track("c", "GND", "Bottom Layer", (1, 0), (1, 100)), track("d", "GND", "Bottom Layer", (1, 100), (49, 100)),
                        track("e", "GND", "Bottom Layer", (49, 100), (49, 0))]
    return g


def test_distance_keeps_plane_layers_between_the_nets_layers():
    # review U9 delta D1: a plane between the net's layers may join it (planes hold no items) -> never "complete"
    for long_track, routed in ((False, None), (True, 250.0)):
        value = sp.distance(_plane_geom_d1(long_track), "J1.1", "J2.1")
        assert value["status"] == "indeterminate" and value["routed_mm"] == routed
        assert any("plane" in r for r in value["indeterminate_reasons"])


def _plane_net_board(n=60):
    """A synthetic plane net: one big GND pour with n x n pads/vias inside it plus a meander of tracks."""
    g = bare()
    g["pads"] = [pad("A", "1", "GND", 0, 0), pad("B", "1", "GND", 30, 0)]
    g["vias"] = [{"unique_id": f"V{i}_{j}", "net": "GND", "x_mm": i * 0.5, "y_mm": j * 0.5 - 5, "diameter_mm": 0.3,
                  "layers": ["Top Layer"]} for i in range(n) for j in range(20)]
    ring = [[-2 + 34 * t / 400, -7] for t in range(400)] + [[32, 7], [-2, 7]]      # a long-edged pour outline
    g["regions"] = [{"kind": "region", "copper": True, "unique_id": "PG", "net": "GND", "layer": "Top Layer",
                     "contours": [{"hole": False, "points_mm": ring}]}]
    return g


def test_n3_distance_on_a_plane_net_is_fast_and_never_below_straight():
    import time
    g = _plane_net_board()
    began = time.monotonic()
    value = sp.distance(g, "A.1", "B.1")
    assert time.monotonic() - began < 5.0
    assert value["routed_mm"] is not None and value["routed_mm"] >= value["straight_mm"] == 30.0
    assert value["routed_lower_bound"] and value["search"]["objects_expanded"] < value["search"]["objects_on_net"]


def test_n3_distance_search_bound_returns_indeterminate_not_a_hang():
    g = _plane_net_board()
    value = sp.distance(g, "A.1", "B.1", max_states=3)
    assert value["routed_mm"] is None and value["status"] == "indeterminate"
    assert any("bound" in r for r in value["indeterminate_reasons"]) and "not determined" in value["routed_note"]
    value = sp.distance(g, "A.1", "B.1", budget_s=0.0)
    assert value["routed_mm"] is None or value["status"] == "indeterminate"


def test_n4_track_detour_and_pad_crossing_count_their_length():
    """Two tracks forming an L: routed = the L (not the diagonal), and pads add centre-to-edge only once."""
    g = bare()
    g["pads"] = [pad("P1", "1", "S", 0, 0), pad("P2", "1", "S", 5, 5)]
    g["tracks"] = [track("t1", "S", "Top Layer", (0, 0), (5, 0)), track("t2", "S", "Top Layer", (5, 0), (5, 5))]
    value = sp.distance(g, "P1.1", "P2.1")
    assert value["status"] == "complete" and value["routed_mm"] == pytest.approx(10.0, abs=0.01)
    assert value["routed_mm"] >= value["straight_mm"]


def _random_board(seed):
    import random
    rnd = random.Random(seed)
    g = bare()
    g["tracks"] = [track(f"t{i}", rnd.choice("AB"), "Top Layer", (rnd.uniform(0, 40), rnd.uniform(0, 40)),
                         (rnd.uniform(0, 40), rnd.uniform(0, 40)), width=rnd.choice((0.1, 0.25)))
                   for i in range(30)]
    g["pads"] = [pad(f"U{i}", "1", rnd.choice("AB"), rnd.uniform(0, 40), rnd.uniform(0, 40)) for i in range(20)]
    return g


def test_clearance_index_matches_brute_force_minimum():
    for seed in range(8):
        g = _random_board(seed)
        board = sp.Board(g)
        items = board.items["Top Layer"]
        brute = min(sp.item_gap(a, b)[0] for a in items if a.net == "A" for b in items if b.net == "B")
        row = {r["layer"]: r for r in sp.clearance(g, "A", "B")["per_layer"]}["Top Layer"]
        assert row["min_gap_mm"] == pytest.approx(round(brute, 3), abs=1e-3), seed


def test_clearance_pair_bound_is_indeterminate_upper_bound():
    g = _plane_net_board()
    g["vias"] += [{"unique_id": f"W{i}", "net": "HV", "x_mm": 40 + i * 0.5, "y_mm": 0, "diameter_mm": 0.3,
                   "layers": ["Top Layer"]} for i in range(400)]
    value = sp.clearance(g, "GND", "HV", max_pairs=1)
    row = {r["layer"]: r for r in value["per_layer"]}["Top Layer"]
    assert value["status"] == "indeterminate" and any("pair bound" in r and "upper bound" in r for r in value["indeterminate_reasons"])
    assert row["min_gap_mm"] is not None and "min_gap_note_bound" in row
    exact = {r["layer"]: r for r in sp.clearance(g, "GND", "HV")["per_layer"]}["Top Layer"]
    assert exact["min_gap_mm"] <= row["min_gap_mm"] and "min_gap_note_bound" not in exact


def _far_apart_board():
    """A 2000-edge pour and a track field 100 mm away: nothing in range of the first rings."""
    g = bare()
    ring = [[50 * math.cos(2 * math.pi * k / 2000), 50 * math.sin(2 * math.pi * k / 2000)] for k in range(2000)]
    g["regions"] = [{"kind": "region", "copper": True, "unique_id": "P", "net": "GND", "layer": "Top Layer",
                     "contours": [{"hole": False, "points_mm": ring}]}]
    g["tracks"] = [track(f"t{i}", "HV", "Top Layer", (160 + i * 0.3, -20), (160 + i * 0.3, 20)) for i in range(300)]
    return g


def test_clearance_time_bound_really_stops_a_long_search():
    import time
    g = _far_apart_board()
    began = time.monotonic()
    value = sp.clearance(g, "GND", "HV", budget_s=0.02)
    assert time.monotonic() - began < 2.0
    assert any("time bound" in r for r in value["indeterminate_reasons"]), value["indeterminate_reasons"]
    exact = {r["layer"]: r for r in sp.clearance(g, "GND", "HV")["per_layer"]}["Top Layer"]
    assert exact["min_gap_mm"] == pytest.approx(160 - 50 - 0.1, abs=0.01)


def test_n3_distance_time_bound_is_what_stops_a_long_search():
    g = bare()
    g["pads"] = [pad("A", "1", "S", 0, 0), pad("B", "1", "S", 0, 100)]
    # a long snake of 0.1 mm tracks: > 512 states before B, so the time check (every 512 states) decides
    points = [(0.0, 0.0)] + [((k % 2) * 0.1, 0.05 * (k + 1)) for k in range(2000)] + [(0.0, 100.0)]
    g["tracks"] = [track(f"s{k}", "S", "Top Layer", points[k], points[k + 1], width=0.01) for k in range(len(points) - 1)]
    value = sp.distance(g, "A.1", "B.1", budget_s=0.0)
    assert value["routed_mm"] is None and value["status"] == "indeterminate"
    assert "time bound" in value["routed_note"] and value["search"]["states"] >= 512


def test_clearance_matches_brute_force_with_pours_holes_and_arcs():
    import random
    for seed in range(10):
        rnd = random.Random(100 + seed)
        g = _random_board(seed)
        outer = [[rnd.uniform(0, 8), rnd.uniform(0, 8)], [rnd.uniform(25, 40), rnd.uniform(0, 8)],
                 [rnd.uniform(25, 40), rnd.uniform(25, 40)], [rnd.uniform(0, 8), rnd.uniform(25, 40)]]
        hole = [[14, 14], [22, 14], [22, 22], [14, 22]]
        g["polygons"] = [{"name": "PB", "net": rnd.choice("AB"), "layer": "Top Layer", "pour_state": "poured",
                          "child_counts": {"tracks": 0, "arcs": 0},
                          "pieces": [{"contours": [{"hole": False, "points_mm": outer}, {"hole": True, "points_mm": hole}]}]}]
        g["arcs"] = [{"unique_id": f"a{i}", "net": rnd.choice("AB"), "layer": "Top Layer", "copper": True,
                      "center_mm": [rnd.uniform(5, 35), rnd.uniform(5, 35)], "radius_mm": rnd.uniform(0.5, 4),
                      "start_deg": rnd.uniform(0, 360), "end_deg": rnd.uniform(0, 360), "width_mm": 0.2, "length_mm": 1.0}
                     for i in range(6)]
        board = sp.Board(g)
        items = board.items["Top Layer"]
        brute = min(sp.item_gap(a, b)[0] for a in items if a.net == "A" for b in items if b.net == "B")
        row = {r["layer"]: r for r in sp.clearance(g, "A", "B")["per_layer"]}["Top Layer"]
        assert row["min_gap_mm"] == pytest.approx(round(brute, 3), abs=1e-3), seed
