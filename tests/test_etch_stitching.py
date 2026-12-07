"""Via stitching/shielding planner over a synthetic pcb.copper.inspect result (no host)."""
from __future__ import annotations

import copy
import math

import pytest

from etch_for_altium import etch_stitching as st

STACK = [{"name": "Top Layer", "kind": "signal"}, {"name": "Bottom Layer", "kind": "signal"}]
ORIGIN = [10_000_000, 5_000_000]


def ring(x1, y1, x2, y2, hole=False):
    return {"hole": hole, "points_mm": [[x1, y1], [x2, y1], [x2, y2], [x1, y2]]}


def pour(layer, contours, net="GND", name=None):
    return {"name": name or f"GND_{layer.split()[0]}", "net": net, "layer": layer, "pour_state": "poured", "pieces": [{"contours": contours}]}


def geometry():
    """20 x 20 mm board, GND poured on both sides with a void around the SIG track and the U1 pads."""
    return {
        "schema": "org.etch.pcb-copper", "version": "1.5.0", "frame": "board", "board_origin_nm": ORIGIN, "layer_stack": copy.deepcopy(STACK),
        "outline": {"contours": [ring(0, 0, 20, 20)], "cutouts": []},
        "pads": [{"designator": "U1", "pin": "1", "net": "VCC", "x_mm": 15.0, "y_mm": 15.0, "rotation_deg": 0.0, "shape": "rectangular",
                  "size_mm": [1.0, 1.0], "offset_mm": [0.0, 0.0], "layers": ["Top Layer"]}],
        "vias": [],
        "tracks": [{"kind": "track", "copper": True, "unique_id": "T1", "net": "SIG", "layer": "Top Layer", "width_mm": 0.25,
                    "start_mm": [2.0, 10.0], "end_mm": [18.0, 10.0], "length_mm": 16.0}],
        "arcs": [],
        "polygons": [pour("Top Layer", [ring(0.3, 0.3, 19.7, 19.7), ring(1.5, 9.5, 18.5, 10.5, hole=True), ring(14.2, 14.2, 15.8, 15.8, hole=True)]),
                     pour("Bottom Layer", [ring(0.3, 0.3, 19.7, 19.7)])],
        "regions": [{"kind": "region", "copper": False, "keepout": True, "layer": "Keep-Out Layer", "unique_id": "K1", "contours": [ring(2, 2, 4, 4)]}],
        "fills": [],
        "components": [{"designator": "U1", "layer": "Top Layer", "bounds_mm": [14.0, 14.0, 16.0, 16.0]}],
    }


def spec(**extra):
    value = {"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.3,
             "stitch": {"region": "pour", "pitch_mm": 2.0}}
    value.update(extra)
    return value


def owned_from(value):
    """What pcb.routing.topology.inspect returns for the applied plan (absolute at_nm, ownership index)."""
    return [{"family": "via", "ownership_index": v["ownership_index"], "geometry": {"at_nm": [r["properties"]["at_nm"][0] + 1, r["properties"]["at_nm"][1] + 1]}}
            for v, r in zip(value["vias"], value["routes"])]


def applied(geo, value, relief=True):
    """The board after the apply + repour: the vias exist and each pour has a relief void around them."""
    geo = copy.deepcopy(geo)
    for v in value["vias"]:
        geo["vias"].append({"unique_id": None, "net": "GND", "x_mm": v["x_mm"], "y_mm": v["y_mm"], "diameter_mm": 0.6, "layers": ["Top Layer", "Bottom Layer"]})
        if relief:
            for poly in geo["polygons"]:
                poly["pieces"][0]["contours"].append(ring(v["x_mm"] - 0.6, v["y_mm"] - 0.6, v["x_mm"] + 0.6, v["y_mm"] + 0.6, hole=True))
    return geo


def test_grid_is_on_pitch_from_the_board_origin_and_clear_of_everything():
    value = st.plan(geometry(), spec())
    assert value["counts"]["desired"] > 40 and value["counts"]["create"] == value["counts"]["desired"]
    for v in value["vias"]:
        assert v["x_mm"] % 2.0 == pytest.approx(0) and v["y_mm"] % 2.0 == pytest.approx(0)
        assert 0.3 + 0.3 <= v["x_mm"] <= 19.7 - 0.3 and 0.3 + 0.3 <= v["y_mm"] <= 19.7 - 0.3   # inside both pours
        assert not (1.5 - 0.3 <= v["y_mm"] <= 10.5 + 0.3 and 1.5 <= v["x_mm"] <= 18.5 and 9.0 < v["y_mm"] < 11.0)  # not in the SIG void
        assert not (2 - 0.6 < v["x_mm"] < 4 + 0.6 and 2 - 0.6 < v["y_mm"] < 4 + 0.6)                        # keepout
        assert not (14 - 0.55 < v["x_mm"] < 16 + 0.55 and 14 - 0.55 < v["y_mm"] < 16 + 0.55)                # component bounds
    assert value["skipped"]["keepout"] >= 1 and value["skipped"]["component"] >= 1 and value["skipped"]["board-edge"] >= 1
    route = value["routes"][0]["properties"]
    assert route["at_nm"] == [int(round(value["vias"][0]["x_mm"] * 1e6)) + ORIGIN[0], int(round(value["vias"][0]["y_mm"] * 1e6)) + ORIGIN[1]]
    assert route["diameter_nm"] == 600000 and route["hole_diameter_nm"] == 300000 and route["net_name"] == "GND"


def test_plan_is_deterministic_and_hash_bound():
    a, b = st.plan(geometry(), spec()), st.plan(geometry(), spec())
    assert a == b and a["plan_sha256"] == st.plan_hash(a)
    tampered = copy.deepcopy(a)
    tampered["routes"].pop()
    assert st.plan_hash(tampered) != tampered["plan_sha256"]
    staggered = st.plan(geometry(), spec(stitch={"region": "pour", "pitch_mm": 2.0, "pattern": "staggered"}))
    assert any(v["x_mm"] % 2.0 == pytest.approx(1.0) for v in staggered["vias"])


def test_clearance_filter_rejects_vias_near_other_net_copper():
    geo = geometry()
    # a VCC track running through solid GND copper on the bottom (no void): vias within 0.3 mm + r of it are dropped
    geo["tracks"].append({"kind": "track", "copper": True, "unique_id": "T2", "net": "VCC", "layer": "Bottom Layer", "width_mm": 0.2,
                          "start_mm": [6.1, 1.0], "end_mm": [6.1, 19.0], "length_mm": 18.0})
    value = st.plan(geo, spec())
    assert all(abs(v["x_mm"] - 6.1) >= 0.1 + 0.3 + 0.3 for v in value["vias"])
    assert value["skipped"].get("clearance", 0) > 0


def test_a_via_needs_own_net_copper_on_every_layer_it_connects():
    geo = geometry()
    geo["polygons"][1] = pour("Bottom Layer", [ring(0.3, 0.3, 10.0, 19.7)])
    value = st.plan(geo, spec())
    assert value["vias"] and all(v["x_mm"] <= 10.0 - 0.3 for v in value["vias"])
    assert value["skipped"]["no-own-copper"] > 0


def test_second_plan_is_empty_even_with_relief_voids_around_the_vias():
    first = st.plan(geometry(), spec())
    after = applied(geometry(), first)
    second = st.plan(after, spec(), owned=owned_from(first))
    assert second["empty"] and second["counts"]["keep"] == first["counts"]["desired"]
    assert [r["id"] for r in second["routes"]] == [r["id"] for r in first["routes"]]


def test_replan_after_a_pour_change_only_touches_the_difference():
    first = st.plan(geometry(), spec())
    after = applied(geometry(), first)
    for poly in after["polygons"]:      # the pours shrink to the left 12 mm
        poly["pieces"][0]["contours"][0] = ring(0.3, 0.3, 12.0, 19.7)
    second = st.plan(after, spec(), owned=owned_from(first))
    gone = {v["ownership_index"] for v in first["vias"] if v["x_mm"] > 12.0 - 0.3}
    assert set(second["changes"]["delete"]) == gone and not second["changes"]["create"]
    assert second["counts"]["keep"] == first["counts"]["desired"] - len(gone)


def test_removal_deletes_the_whole_group_and_then_plans_empty():
    first = st.plan(geometry(), spec())
    removal = st.plan(applied(geometry(), first), st.removal_spec("GND", "stitch-gnd"), owned=owned_from(first))
    assert removal["counts"]["desired"] == 0 and len(removal["changes"]["delete"]) == first["counts"]["desired"] and removal["routes"] == []
    assert st.plan(geometry(), st.removal_spec("GND", "stitch-gnd"))["empty"]


def test_shield_rows_follow_the_track_at_the_offset():
    geo = geometry()
    geo["polygons"][0] = pour("Top Layer", [ring(0.3, 0.3, 19.7, 19.7), ring(1.5, 9.6, 18.5, 10.4, hole=True)])
    value = st.plan(geo, {"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.2,
                          "shield": [{"net": "SIG", "pitch_mm": 1.5, "offset_mm": 1.0}]})
    ys = sorted({v["y_mm"] for v in value["vias"]})
    assert ys == [pytest.approx(9.0), pytest.approx(11.0)] and value["counts"]["shield"] == len(value["vias"]) >= 16
    xs = sorted(v["x_mm"] for v in value["vias"] if v["y_mm"] == pytest.approx(11.0))
    assert all(b - a == pytest.approx(1.5) for a, b in zip(xs, xs[1:]))


def test_shield_and_grid_keep_the_minimum_spacing():
    geo = geometry()
    value = st.plan(geo, spec(shield=[{"net": "SIG", "pitch_mm": 1.0, "offset_mm": 0.9}]))
    points = [(v["x_mm"], v["y_mm"]) for v in value["vias"]]
    assert all(math.dist(a, b) >= 0.9 - 1e-9 for i, a in enumerate(points) for b in points[i + 1:])


def test_ownership_index_lives_in_the_topology_band_and_collisions_get_a_suffix():
    index = st.ownership_index("stitch-gnd", "GND@0,0")
    assert index & 0x60000000 == 0x20000000 and index & 0xFFFF
    assert st.ownership_index("stitch-gnd", "GND@0,0") != st.ownership_index("stitch-gnd", "GND@0,0#1")
    value = st.plan(geometry(), spec())
    assert len({v["ownership_index"] for v in value["vias"]}) == len(value["vias"])


def test_clearance_defaults_to_the_largest_enabled_clearance_rule():
    setup = {"rules": [{"kind": "clearance", "enabled": True, "properties": {"gap_nm": 200000}},
                       {"kind": "clearance", "enabled": True, "properties": {"gap_nm": 300000}},
                       {"kind": "clearance", "enabled": False, "properties": {"gap_nm": 900000}}]}
    value = st.plan(geometry(), {k: v for k, v in spec().items() if k != "clearance_mm"}, board_setup=setup)
    assert value["spec"]["clearance_mm"] == pytest.approx(0.3)


@pytest.mark.parametrize("bad, message", [({"net": "GND"}, "diameter_mm"), ({**spec(), "colour": 1}, "unknown"),
                                         ({**spec(), "stitch": {"region": "pour", "pitch_mm": 2, "pattern": "hex"}}, "pattern"),
                                         ({"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}}, "stitch and/or shield")])
def test_spec_errors(bad, message):
    with pytest.raises(st.StitchError, match=message):
        st.normalize_spec(bad)


def test_mcad_component_bounds_replace_the_text_inclusive_copper_bounds():
    geo = geometry()
    geo["components"] = [{"designator": "U1", "layer": "Top Layer", "bounds_mm": [8.0, 12.0, 19.0, 19.0]}]   # spans its text
    mcad = {"components": [{"designator": "U1", "bounds_nm": [ORIGIN[0] + 14_000_000, ORIGIN[1] + 14_000_000, ORIGIN[0] + 16_000_000, ORIGIN[1] + 16_000_000]}]}
    wide, tight = st.plan(geo, spec()), st.plan(geo, spec(), mcad=mcad)
    assert tight["counts"]["desired"] > wide["counts"]["desired"] and tight["courtyards"] == "mcad component bounds"
    assert not any(14 - 0.55 < v["x_mm"] < 16 + 0.55 and 14 - 0.55 < v["y_mm"] < 16 + 0.55 for v in tight["vias"])


def test_kept_via_whose_relief_merges_with_a_neighbouring_void_stays():
    geo = geometry()
    value = st.plan(geo, {"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.2,
                          "shield": [{"net": "SIG", "pitch_mm": 1.5, "offset_mm": 1.2}]})
    assert value["counts"]["shield"] > 0
    after = applied(geo, value, relief=False)
    for poly in after["polygons"][:1]:   # the SIG void grows to swallow the vias' reliefs: one hole along the track
        poly["pieces"][0]["contours"][1] = ring(1.5, 8.2, 18.5, 11.8, hole=True)
    second = st.plan(after, {"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.2,
                             "shield": [{"net": "SIG", "pitch_mm": 1.5, "offset_mm": 1.2}]}, owned=owned_from(value))
    assert second["empty"], second["changes"]


def test_a_pour_returned_as_tiles_counts_as_one_copper_area():
    geo = geometry()
    for poly in geo["polygons"]:     # Altium hands a pour back as a mosaic of pieces with straight shared seams
        whole = poly["pieces"][0]["contours"]
        holes = [c for c in whole if c["hole"]]
        poly["pieces"] = [{"contours": [ring(0.3, 0.3, 10.0, 19.7)] + [h for h in holes if h["points_mm"][0][0] < 10]},
                          {"contours": [ring(10.0, 0.3, 19.7, 19.7)] + [h for h in holes if h["points_mm"][0][0] >= 10]}]
    geo["polygons"][0]["pieces"][0]["contours"].append(ring(1.5, 9.5, 18.5, 10.5, hole=True))
    tiled, whole = st.plan(geo, spec()), st.plan(geometry(), spec())
    assert any(v["x_mm"] == pytest.approx(10.0) for v in tiled["vias"])
    assert [v["id"] for v in tiled["vias"]] == [v["id"] for v in whole["vias"]]


def test_relief_connected_vias_are_flagged():
    relief = {"rules": [{"kind": "polygon-connect", "scope1": "All", "enabled": True, "properties": {"connect_style": 0}}]}
    direct = {"rules": relief["rules"] + [{"kind": "polygon-connect", "scope1": "IsVia", "enabled": True, "properties": {"connect_style": 1}}]}
    assert st.plan(geometry(), spec(), board_setup=relief)["warnings"] and not st.plan(geometry(), spec(), board_setup=direct)["warnings"]
