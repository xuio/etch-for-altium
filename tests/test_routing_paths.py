"""Routing paths (etch_routing_paths.py) and the host side they rely on (PcbRoutingPathActions.cs, topology ownership,
the via/plane rule kinds). etch does not route; these check the geometry expansion of the caller's paths."""
from __future__ import annotations

import hashlib
import math
from pathlib import Path

import pytest

from etch_for_altium import etch_routing_paths as rp
from etch_for_altium.etch_stitching import ownership_index

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"

CONTEXT = {
    "path": "C:\\w\\b.PcbDoc", "sha256": "ab" * 32, "board_origin_nm": [10_000_000, 20_000_000],
    "layers": {"columns": ["name", "kind"], "rows": [["Top Layer", "signal"], ["Internal Plane 1", "plane"], ["Mid-Layer 1", "signal"], ["Bottom Layer", "signal"]]},
    "pads": {"columns": ["pad", "net", "x", "y", "layer", "size_x", "size_y"], "rows": [
        ["U1.A1", "SIG", 0.0, 0.0, "Top Layer", 0.45, 0.45], ["U1.A2", "PWR", 1.0, 0.0, "Top Layer", 0.45, 0.45],
        ["U1.B1", "GND", 0.0, -1.0, "Top Layer", 0.45, 0.45], ["U2.1", "SIG", 5.0, 3.0, "Top Layer", 0.6, 0.6],
        ["J1.1", "DP", 0.0, 10.0, "Top Layer", 0.6, 0.6], ["J1.2", "DN", 0.0, 9.5, "Top Layer", 0.6, 0.6]]},
    "rules": {
        "width": {"columns": [], "rows": [["SIG", "*", 0.1, 0.1, 0.5, "Width"], ["PWR", "Top Layer", 0.2, 0.3, 1.0, "WidthPower"],
                                          ["PWR", "Bottom Layer", 0.2, 0.25, 1.0, "WidthPower"], ["DP", "*", 0.1, 0.12, 0.5, "Width"],
                                          ["DN", "*", 0.1, 0.12, 0.5, "Width"], ["B0", "*", 0.1, 0.1, 0.5, "Width"],
                                          ["B1", "*", 0.1, 0.1, 0.5, "Width"], ["B2", "*", 0.1, 0.1, 0.5, "Width"]]},
        "via": {"columns": [], "rows": [[n, 0.4, 0.45, 0.6, 0.2, 0.25, 0.3, "RoutingVias"] for n in ("SIG", "PWR", "DP", "DN", "GND")]},
        "diff_pair": {"columns": [], "rows": [["DP", 0.1, 0.12, 0.1, 0.15, "USB"], ["DN", 0.1, 0.12, 0.1, 0.15, "USB"]]},
        "clearance": {"columns": [], "rows": []},
    },
}


def _expand(paths, **spec):
    return rp.expand({"batch": "t", "paths": paths, **spec}, rp.Rules(CONTEXT))


def _tracks(pieces, net=None):
    return [p for p in pieces if p["kind"] == "track" and (net is None or p["net"] == net)]


# ----------------------------------------------------------------------------------------------- corner styles

def test_corner_styles_lay_out_like_the_interactive_router():
    assert rp.expand_corners([(0, 0), (3, 1)], "any", None) == [(0, 0), (3, 1)]
    assert rp.expand_corners([(0, 0), (3, 1)], "45", None) == [(0, 0), (2.0, 0.0), (3, 1)]
    assert rp.expand_corners([(0, 0), (3, 1)], "45", "diagonal-first") == [(0, 0), (1.0, 1.0), (3, 1)]
    assert rp.expand_corners([(0, 0), (3, 1)], "90", None) == [(0, 0), (3, 0), (3, 1)]
    assert rp.expand_corners([(0, 0), (3, 1)], "90", "y-first") == [(0, 0), (0, 1), (3, 1)]
    # A straight run through a waypoint stays one segment; a pure diagonal needs no bend.
    assert rp.expand_corners([(0, 0), (1, 0), (2, 0)], "45", None) == [(0, 0), (2, 0)]
    assert rp.expand_corners([(0, 0), (2, 2)], "45", None) == [(0, 0), (2, 2)]


def test_every_segment_of_a_45_path_is_a_multiple_of_45_degrees():
    pieces, _ = _expand([{"id": "a", "net": "SIG", "layer": "Top Layer", "style": "45", "points": ["U1.A1", [3.3, 1.7], [7.1, -2.2], "U2.1"]}])
    for p in _tracks(pieces):
        angle = math.degrees(math.atan2(p["b"][1] - p["a"][1], p["b"][0] - p["a"][0])) % 45
        assert min(angle, 45 - angle) < 1e-6
    assert pieces[0]["a"] == (0.0, 0.0) and pieces[-1]["b"] == (5.0, 3.0)   # snapped to the pad centres


def test_arc_corners_are_tangent_and_keep_the_radius():
    pieces = rp.segments([(0, 0), (2, 0), (2, 2)], arc_radius=0.5)
    track_in, arc, track_out = pieces
    assert arc["kind"] == "arc" and arc["r"] == pytest.approx(0.5)
    assert track_in["b"] == pytest.approx(arc["p1"]) and track_out["a"] == pytest.approx(arc["p2"])
    for point in (arc["p1"], arc["p2"]):
        assert math.dist(point, arc["c"]) == pytest.approx(0.5)
    assert (arc["start"], arc["end"]) == pytest.approx((270.0, 0.0))          # left turn: counter-clockwise
    right = rp.segments([(0, 0), (2, 0), (2, -2)], arc_radius=0.5)[1]
    assert (right["start"], right["end"]) == pytest.approx((0.0, 90.0))       # right turn: start/end swapped


def test_arc_that_does_not_fit_is_reduced_and_noted():
    notes: list[str] = []
    pieces = rp.segments([(0, 0), (0.2, 0), (0.2, 2)], arc_radius=1.0, notes=notes, where="path x")
    arc = next(p for p in pieces if p["kind"] == "arc")
    assert arc["r"] == pytest.approx(0.2) and "reduced" in notes[0]


def test_miter_cuts_each_corner_with_a_chamfer():
    pieces = rp.segments([(0, 0), (2, 0), (2, 2)], miter=0.3)
    assert [p["kind"] for p in pieces] == ["track"] * 3
    assert pieces[1]["a"] == pytest.approx((1.7, 0)) and pieces[1]["b"] == pytest.approx((2, 0.3))


@pytest.mark.parametrize("style,extra", [("any", {}), ("45", {}), ("45-arc", {"arc_radius_mm": 0.3}), ("90", {}),
                                         ("90-arc", {"arc_radius_mm": 0.3}), ("rounded", {"arc_radius_mm": 0.3})])
def test_every_style_expands_a_connected_path(style, extra):
    pieces, _ = _expand([{"id": "p", "net": "SIG", "layer": "Top Layer", "style": style, "points": ["U1.A1", [2.4, 1.3], "U2.1"], **extra}])
    ends = [(p["a"], p["b"]) if p["kind"] == "track" else (p["p1"], p["p2"]) for p in pieces]
    assert ends[0][0] == pytest.approx((0, 0)) and ends[-1][1] == pytest.approx((5, 3))
    for (_, b), (a, _) in zip(ends, ends[1:]):
        assert a == pytest.approx(b)
    assert any(p["kind"] == "arc" for p in pieces) == (style in rp.ARC_STYLES)


# ----------------------------------------------------------------------------------------------- pair, bus, escape, rules

def test_differential_pair_uses_the_pair_rule_and_concentric_arcs():
    pieces, _ = _expand([{"id": "usb", "pair": {"p": "DP", "n": "DN"}, "layer": "Top Layer", "style": "90-arc", "arc_radius_mm": 1.0,
                          "points": [[2, 9.75], [6, 9.75], [6, 14]]}])
    arcs = {p["net"]: p for p in pieces if p["kind"] == "arc"}
    assert arcs["DP"]["c"] == pytest.approx(arcs["DN"]["c"])                    # same centre
    assert abs(arcs["DP"]["r"] - arcs["DN"]["r"]) == pytest.approx(0.15 + 0.12)  # gap + width apart
    first = {p["net"]: p for p in _tracks(pieces) if p["a"][0] == pytest.approx(2)}
    assert first["DP"]["a"][1] - first["DN"]["a"][1] == pytest.approx(0.27)
    assert all(p["width"] == 0.12 for p in _tracks(pieces))


def test_pair_start_pads_join_the_pair_to_its_pads():
    pieces, _ = _expand([{"id": "usb", "pair": {"p": "DP", "n": "DN"}, "layer": "Top Layer", "points": [[2, 9.75], [6, 9.75]],
                          "start_pads": ["J1.1", "J1.2"]}])
    starts = {p["net"]: p["a"] for p in _tracks(pieces) if p["a"][0] == 0}
    assert starts == {"DP": (0.0, 10.0), "DN": (0.0, 9.5)}


def test_bus_lays_parallel_paths_at_the_pitch():
    pieces, _ = _expand([{"id": "bus", "bus": {"nets": ["B0", "B1", "B2"], "pitch_mm": 0.3}, "layer": "Top Layer", "style": "45",
                          "points": [[0, 0], [4, 2]]}])
    firsts = sorted(p["a"][1] for p in _tracks(pieces) if p["a"][0] == pytest.approx(0))
    assert firsts == pytest.approx([-0.3, 0.0, 0.3])


def test_widths_and_vias_follow_the_dominant_rules_per_layer():
    pieces, _ = _expand([{"id": "pw", "net": "PWR", "layer": "Top Layer", "points": ["U1.A2", {"via": [1.5, 0.5], "layer": "Bottom Layer"}, [4, 0.5]]}])
    top, bottom = _tracks(pieces)
    via = next(p for p in pieces if p["kind"] == "via")
    assert (top["layer"], top["width"]) == ("Top Layer", 0.3) and (bottom["layer"], bottom["width"]) == ("Bottom Layer", 0.25)
    assert (via["diameter"], via["hole"], via["at"]) == (0.45, 0.25, (1.5, 0.5))


def test_escape_lays_one_dogbone_stub_from_the_pitch():
    pieces, _ = _expand([{"id": "e1", "escape": {"pad": "U1.A1", "dir": "NW"}}])
    track = _tracks(pieces)[0]
    via = next(p for p in pieces if p["kind"] == "via")
    assert track["net"] == "SIG" and track["layer"] == "Top Layer"
    assert via["at"] == pytest.approx((-0.5, 0.5))                              # half the 1.0 mm pitch on the diagonal


def test_routes_are_absolute_nanometres_with_unique_ids():
    pieces, _ = _expand([{"id": "a", "net": "SIG", "layer": "Top Layer", "style": "45-arc", "arc_radius_mm": 0.2,
                          "points": ["U1.A1", [2, 0], {"via": [2, 1]}]}])
    routes = rp.routes(pieces, [10_000_000, 20_000_000], ("Top Layer", "Bottom Layer"))
    assert len({r["id"] for r in routes}) == len(routes)
    assert routes[0]["properties"]["start_nm"] == [10_000_000, 20_000_000]
    via = next(r for r in routes if r["family"] == "via")
    assert via["properties"]["start_layer"] == "Top Layer" and via["properties"]["stop_layer"] == "Bottom Layer"
    arc = next(r for r in routes if r["family"] == "arc")
    assert set(arc["properties"]) == {"net_name", "layer", "center_nm", "radius_nm", "line_width_nm", "start_angle_udeg", "end_angle_udeg"}


@pytest.mark.parametrize("path,message", [
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "style": "spline", "points": [[0, 0], [1, 1]]}, "not one of"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "style": "45-arc", "points": [[0, 0], [1, 1]]}, "needs arc_radius_mm"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "style": "45", "arc_radius_mm": 1, "points": [[0, 0], [1, 1]]}, "arc styles only"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "style": "90", "bend": "diagonal-first", "points": [[0, 0], [1, 1]]}, "does not apply"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "points": ["U9.1", [1, 1]]}, "not found"),
    ({"id": "x", "net": "NOPE", "layer": "Top Layer", "points": [[0, 0], [1, 1]]}, "no width rule"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "points": [[0, 0]]}, "at least two"),
    ({"id": "x", "net": "SIG", "layer": "Top Layer", "points": [[0, 0], [1, 1]], "autoroute": True}, "unknown field"),
    ({"id": "x", "bus": {"nets": ["B0"], "pitch_mm": 0.3}, "layer": "Top Layer", "points": [[0, 0], [1, 1]]}, "two or more"),
])
def test_refusals(path, message):
    with pytest.raises(rp.RouteError, match=message):
        _expand([path])


def test_duplicate_path_ids_are_refused():
    with pytest.raises(rp.RouteError, match="duplicate path id"):
        _expand([{"id": "a", "net": "SIG", "layer": "Top Layer", "points": [[0, 0], [1, 0]]}] * 2)


# ----------------------------------------------------------------------------------------------- ownership

def test_ownership_without_collisions_is_the_hash_existing_tags_use():
    ids = [f"r{i}" for i in range(50)]
    owners = rp.assign_ownership("route-x", ids)
    assert all(owners[i] == ownership_index("route-x", i) for i in ids if list(ownership_index("route-x", j) for j in ids).count(ownership_index("route-x", i)) == 1)


def test_thousands_of_routes_get_distinct_ownership_indices():
    ids = [f"path{i}/NET{i % 97}/track{i % 7}" for i in range(5000)]
    owners = rp.assign_ownership("route-bga", ids)
    assert len(set(owners.values())) == 5000
    hashed = [ownership_index("route-bga", i) for i in ids]
    assert len(set(hashed)) < 5000          # the plain 16-bit hash does collide at this size
    assert all(v >> 16 == rp.ownership_namespace("route-bga") >> 16 for v in owners.values())
    assert rp.assign_ownership("route-bga", list(reversed(ids))) == owners   # order-independent


def test_host_allocation_matches_the_python_mirror():
    source = (PLUGIN / "PcbTopologyActions.cs").read_text(encoding="utf-8")
    body = source[source.index("internal static Dictionary<string, int> AssignOwnership"):]
    body = body[:body.index("\n    }\n") + 6]
    assert "list.Order(StringComparer.Ordinal)" in body and "item == 0xFFFF ? 1 : item + 1" in body
    assert 'AssignOwnership(prefix, specs.Select(spec => Required(spec, "id")), "DUPLICATE_ROUTE_OWNERSHIP")' in source
    assert 'AssignOwnership(scope, specs.Select(spec => Required(spec, "id")), "DUPLICATE_TEARDROP_OWNERSHIP")' in source
    assert source.count("var ownership = OwnershipIndex(prefix, id);\n                    if (!desired.Add(ownership))\n                        throw new ApiException(400, \"DUPLICATE_ROUTE_OWNERSHIP\"") == 0


# ----------------------------------------------------------------------------------------------- plan and apply

def _plan(violations=(), owned_before=0, spec=None):
    spec = spec or {"batch": "b1", "paths": [{"id": "a", "net": "SIG", "layer": "Top Layer", "style": "45", "points": ["U1.A1", "U2.1"]}]}
    seen = {}

    def check(primitives, ignore):
        seen["primitives"], seen["ignore"] = primitives, ignore
        return {"violations": list(violations), "violation_count": len(violations), "checked_pairs": 3}
    return rp.build_plan(spec, CONTEXT, check, owned_before=owned_before), seen


def test_plan_checks_every_primitive_and_ignores_its_own_batch():
    plan, seen = _plan()
    assert seen["ignore"] == "route-b1" and len(seen["primitives"]) == len(plan["routes"]) == 2
    assert {p["group"] for p in seen["primitives"]} == {"a"}            # "path" would be taken for a file path
    assert plan["plan_sha256"] == rp.plan_hash(plan) and plan["violation_count"] == 0
    assert plan["source"] == {"path": CONTEXT["path"], "sha256": CONTEXT["sha256"]}


def test_plan_returns_only_the_violations():
    plan, _ = _plan(violations=[{"path": "a", "id": "a/SIG/track1", "against": "pad U1.A2", "at_mm": [0.5, 0], "rule": "Clearance"}])
    assert plan["violation_count"] == 1 and plan["violations"][0]["rule"] == "Clearance"
    assert any("violation a a/SIG/track1 vs pad U1.A2" in line for line in rp.plan_lines(plan))


class _Bridge:
    def __init__(self):
        self.calls = []

    def call(self, action, params):
        self.calls.append(action)
        return {"result": {"output_sha256": "cd" * 32, "changes": [{"op": "create"}]}}


def test_apply_refuses_an_edited_plan_violations_and_unasked_replacement(monkeypatch):
    plan, _ = _plan()
    edited = {**plan, "routes": plan["routes"][:1]}
    with pytest.raises(rp.RouteError, match="unmodified"):
        rp.host_apply(_Bridge(), edited)
    bad, _ = _plan(violations=[{"path": "a"}])
    with pytest.raises(rp.RouteError, match="violation"):
        rp.host_apply(_Bridge(), bad)
    owned, _ = _plan(owned_before=4)
    with pytest.raises(rp.RouteError, match="--replace"):
        rp.host_apply(_Bridge(), owned)


def test_apply_is_bound_to_the_board_hash(monkeypatch):
    from etch_for_altium import etch_daily
    plan, _ = _plan()

    class Stager:
        digest = "sha256:" + "ef" * 32

        def __init__(self, *_):
            pass

        def remote_sha256(self, _path):
            return Stager.digest
    monkeypatch.setattr(etch_daily, "Stager", Stager)
    monkeypatch.setattr(etch_daily, "load_settings", lambda: {})
    with pytest.raises(rp.RouteError, match="changed since the plan"):
        rp.host_apply(_Bridge(), plan)
    Stager.digest = "sha256:" + "ab" * 32
    bridge = _Bridge()
    done = rp.host_apply(bridge, plan)
    assert bridge.calls == ["pcb.drc", "pcb.routing.topology.apply", "pcb.maintenance.run", "pcb.drc", "pcb.routing.quality"] and done["changes"]["create"] == 1
    assert done["drc"]["added_count"] == 0 and "quality" in done
    bridge = _Bridge()
    rp.host_apply(bridge, plan, drc=False, quality=False)
    assert bridge.calls == ["pcb.routing.topology.apply", "pcb.maintenance.run"]


# ----------------------------------------------------------------------------------------------- host source

def test_host_check_is_read_only_and_uses_the_shared_rule_gate():
    source = (PLUGIN / "PcbRoutingPathActions.cs").read_text(encoding="utf-8")
    assert "ReadOnlyDocumentGuard.Begin(document, path, action" in source and "guard.Seal(" in source
    assert "GeometryDistanceActions.GatedActualCheck(board, mine.Primitive, other, clearance" in source
    assert ".AddPCBObject(" not in source and ".ActualCheck(" not in source
    assert "Internal_FindDominantRuleForObject(probe" in source and "eRule_RoutingViaStyle" in source
    actions = (PLUGIN / "ManagedActions.cs").read_text(encoding="utf-8")
    assert '"pcb.routing.context" => PcbRoutingPathActions.Context' in actions
    assert '"pcb.routing.paths.check" => PcbRoutingPathActions.Check' in actions
    assert "PcbRoutingPathActions.cs" in (ROOT / "native/managed-plugin/src/Etch.Worker/Etch.Worker.csproj").read_text(encoding="utf-8")


def test_via_and_plane_rule_kinds_are_written_and_read_back():
    rules = (PLUGIN / "PcbRuleActions.cs").read_text(encoding="utf-8")
    for kind, native, setter in (
        ("routing-via-style", "eRule_RoutingViaStyle", "viaStyle.SetState_PreferedHoleWidth("),
        ("plane-connect", "eRule_PowerPlaneConnectStyle", "IPCB_PowerPlaneConnectStyleRuleHelper.SetState_PlaneConnectStyle("),
        ("plane-clearance", "eRule_PowerPlaneClearance", "((PCB.IPCB_PowerPlaneClearanceRule)rule).SetState_Clearance("),
    ):
        assert f'["{kind}"] = AltiumEnum.Value<PCB.TRuleKind>("{native}")' in rules
        assert f'case "{kind}":' in rules and setter in rules
        assert f'"{native}" => (object)new' in rules
        assert f'"{kind}" => [' in rules
    from etch_for_altium import etch_board
    assert etch_board.RULE_KINDS["plane-clearance"] == "PowerPlaneClearance"
    assert etch_board.RULE_KINDS["routing-via-style"] == "RoutingViaStyle"


def test_an_arc_ending_at_zero_degrees_is_written_as_360():
    pieces = rp.segments([(0, 0), (2, 0), (2, 2)], arc_radius=0.5)
    routes = rp.routes([{**p, "path": "a", "net": "SIG", "layer": "Top Layer", "width": 0.1} for p in pieces], [0, 0], ("Top Layer", "Bottom Layer"))
    arc = next(r for r in routes if r["family"] == "arc")["properties"]
    assert (arc["start_angle_udeg"], arc["end_angle_udeg"]) == (270_000_000, 360_000_000)
