"""Via stitching/shielding planner over a synthetic pcb.copper.inspect result (no host)."""
from __future__ import annotations

import copy
import json
import math

import pytest

from etch_for_altium import etch_stitching as st
from etch_for_altium.managed_bridge import ManagedBridgeError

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


SHIELD = {"net": "GND", "via": {"diameter_mm": 0.6, "hole_mm": 0.3}, "clearance_mm": 0.2}


def fence_plan(generators, ys=(9.0, 11.0), xs=range(3, 18), op="create"):
    """What a full pcb.via_fence.plan returns for the shield generators (absolute sites_nm)."""
    sites = [[ORIGIN[0] + int(x * st.NM), ORIGIN[1] + int(y * st.NM)] for y in ys for x in xs]
    return {"managed_prefix": "stitch-gnd-fence", "generators": generators,
            "changes": [{"id": generators[0]["id"], "kind": "fence", "op": op, "via_count": len(sites), "sites_nm": sites}]}


def test_shield_rows_become_via_fence_generators():
    norm = st.normalize_spec({**SHIELD, "shield": [{"net": "SIG", "pitch_mm": 1.5, "offset_mm": 1.0}]})
    (gen,) = st.fence_generators(norm, geometry())
    assert gen == {"id": "shield-SIG", "kind": "fence", "net": "GND", "via": {"diameter_nm": 600_000, "hole_nm": 300_000},
                   "pitch_nm": 1_500_000, "offset_nm": 1_000_000, "along": {"net": "SIG"}, "sides": "both",
                   "start_layer": "Top Layer", "stop_layer": "Bottom Layer"}
    norm = st.normalize_spec({**SHIELD, "shield": [{"net": "SIG", "pitch_mm": 1.5, "layers": ["Top Layer"], "sides": "left"}]})
    (gen,) = st.fence_generators(norm, geometry())
    assert gen["id"] == "shield-SIG@Top Layer" and gen["along"] == {"net": "SIG", "layer": "Top Layer"} and gen["sides"] == "left"
    assert gen["offset_nm"] == 625_000          # default: half the 0.25 mm track + 0.2 mm clearance + 0.3 mm via radius
    assert st.fence_generators(st.normalize_spec(st.removal_spec("GND", "stitch-gnd")), geometry()) == []
    with pytest.raises(st.StitchError, match="same layers"):
        st.fence_generators(st.normalize_spec({**SHIELD, "shield": [{"net": "SIG", "pitch_mm": 1.5}] * 2}), geometry())


def test_shield_rows_need_the_via_fence_plan():
    with pytest.raises(st.StitchError, match="pcb.via_fence"):
        st.plan(geometry(), spec(shield=[{"net": "SIG", "pitch_mm": 1.0, "offset_mm": 0.9}]))


def test_grid_keeps_the_minimum_spacing_to_the_fence_sites_and_replans_empty():
    shield = spec(shield=[{"net": "SIG", "pitch_mm": 1.0, "offset_mm": 1.0}])
    fence = fence_plan(st.fence_generators(st.normalize_spec(shield), geometry()))
    value = st.plan(geometry(), shield, fence=fence)
    sites = [((x - ORIGIN[0]) / st.NM, (y - ORIGIN[1]) / st.NM) for x, y in fence["changes"][0]["sites_nm"]]
    gap = value["spec"]["min_spacing_mm"]
    assert value["counts"]["shield"] == len(sites) and value["counts"]["grid"] > 0 and not value["empty"]
    assert all(math.dist((v["x_mm"], v["y_mm"]), s) >= gap - 1e-9 for v in value["vias"] for s in sites)
    assert "sites_nm" not in value["fence"]["changes"][0] and value["fence"]["managed_prefix"] == "stitch-gnd-fence"
    noop = fence_plan(fence["generators"], op="noop")
    again = st.plan(applied(geometry(), value), shield, owned=owned_from(value), fence=noop)
    assert again["empty"], again["changes"]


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


def _job_error(code, native_code=None, native_details=None, message="Native PCB topology mutation failed; original restored."):
    """A failed host job as ManagedBridgeError carries it (shape recorded from STITCH5 proof c, job 55452041...)."""
    details = {"error": f"Etch.Plugin.ApiException: {native_code}", "native_code": native_code, "native_details": native_details or {}, "backup": None}
    return ManagedBridgeError(409, {"status": "failed", "action": "pcb.routing.topology.apply",
                                    "error": {"code": code, "message": message, "details": details, "retryable": False}})


def _guarded_bridge(calls, *, fence_error=None, undo_error=None, post=None, undo_drc_after=5, reread=None):
    """Fake host that behaves like AD26: the grid write reports the unique ids it set, but its save/reopen gives the
    vias fresh ids (vias have no persisted UniqueId, D3); ownership (UnionIndex) persists. remove_unique_ids answers
    the recorded ROUTE_REMOVE_ID_NOT_OWNED refusal for ids the board does not have; a desired-state write deletes the
    owned indexes not desired. copper/topology inspect reads are not logged in `calls`; `reread` edits the re-read."""
    state = {"undone": False, "owned": {}}

    class Bridge:
        removed = None

        def call(self, action, params):
            if action == "pcb.copper.inspect":
                return post if state["undone"] and post is not None else geometry()
            if action == "pcb.routing.topology.inspect":
                routes = [{"family": "via", "ownership_index": i, "unique_id": u} for i, u in sorted(state["owned"].items())]
                return {"routes": reread(routes) if reread else routes}
            calls.append((action, params.get("expected_sha256"), params.get("repour"), params.get("drc")))
            if action == "pcb.via_fence.apply" and fence_error:
                raise fence_error if isinstance(fence_error, Exception) else RuntimeError(fence_error)
            touched = {"mode": "touched", "repoured_count": 1, "untouched_count": 28, "repoured": [{"name": "GND_Top", "net": "GND"}], "skipped": []}
            drc = {"before": 5, "after": 5, "added_count": 0, "removed_count": 0, "allowed_new": 0, "added": []}
            prefix = params.get("managed_prefix")
            if action == "pcb.routing.topology.apply" and state["owned"]:   # the second routing write: the compensation
                if undo_error:
                    raise undo_error if isinstance(undo_error, Exception) else RuntimeError(undo_error)
                if params.get("remove_unique_ids") is not None:
                    foreign = sorted(set(params["remove_unique_ids"]) - set(state["owned"].values()))
                    if foreign:
                        raise _job_error("PCB_ROUTING_TOPOLOGY_ROLLED_BACK", "ROUTE_REMOVE_ID_NOT_OWNED", {"unique_ids": foreign})
                desired = {st.ownership_index(prefix, r["id"]) for r in params["routes"]}
                gone = sorted(i for i in state["owned"] if i not in desired)
                Bridge.removed = gone
                state["undone"] = True
                return {"output_sha256": "dd", "changes": [{"op": "delete", "native_id": None, "ownership_index": i} for i in gone] +
                        [{"op": "noop", "id": r["id"], "ownership_index": st.ownership_index(prefix, r["id"])} for r in params["routes"]],
                        "repour": touched, "drc": {**drc, "before": 7, "after": undo_drc_after}}
            routes = params.get("routes") or []
            creates = [{"op": "create", "id": r["id"], "unique_id": f"U{n:07d}", "ownership_index": st.ownership_index(prefix, r["id"])} for n, r in enumerate(routes)]
            if action == "pcb.routing.topology.apply":
                state["owned"] = {row["ownership_index"]: f"R{n:07d}" for n, row in enumerate(creates)}   # fresh ids after save/reopen
            return {"pcb.routing.topology.apply": {"output_sha256": "bb", "backup": "b1", "changes": creates, "repour": touched, "drc": drc},
                    "pcb.via_fence.apply": {"status": "applied", "output_sha256": "cc", "changes": [{"op": "create"}], "repour": touched, "drc": drc}}[action]
    return Bridge()


def test_host_apply_guards_the_grid_and_the_fence_without_a_board_repour(monkeypatch):
    shield = spec(shield=[{"net": "SIG", "pitch_mm": 1.0, "offset_mm": 1.0}])
    fence = fence_plan(st.fence_generators(st.normalize_spec(shield), geometry()))
    value = st.plan(geometry(), shield, fence=fence, source={"path": "C:/w/b.PcbDoc", "sha256": "aa"})
    calls = []
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa" if not calls else "cc")
    out = st.host_apply(_guarded_bridge(calls), value)
    # default: each native write repours only the touched pours and is DRC-gated; no pcb.maintenance.run repour-all
    assert calls == [("pcb.routing.topology.apply", "aa", "touched", True), ("pcb.via_fence.apply", "bb", "touched", True)]
    assert out["repour"] == {"mode": "touched", "repoured_count": 1, "untouched_count": 28, "repoured": ["GND_Top"]}
    assert out["drc"]["added_count"] == 0 and out["fence"]["repour"]["repoured_count"] == 1 and out["output_sha256"] == "cc"
    calls.clear()
    fence_only = st.plan(applied(geometry(), value), shield, owned=owned_from(value), fence=fence, source={"path": "C:/w/b.PcbDoc", "sha256": "aa"})
    st.host_apply(_guarded_bridge(calls), fence_only, repour=False, drc=False)
    assert calls == [("pcb.via_fence.apply", "aa", "none", False)]
    calls.clear()
    st.host_apply(_guarded_bridge(calls), fence_only, repour="all")
    assert calls == [("pcb.via_fence.apply", "aa", "all", True)]
    with pytest.raises(st.StitchError, match="repour must be one of"):
        st.host_apply(_guarded_bridge(calls), fence_only, repour="board")


def _shield_plan(pitch_mm=2.0):
    shield = spec(shield=[{"net": "SIG", "pitch_mm": 1.0, "offset_mm": 1.0}], stitch={"region": "pour", "pitch_mm": pitch_mm})
    fence = fence_plan(st.fence_generators(st.normalize_spec(shield), geometry()))
    return shield, fence, st.plan(geometry(), shield, fence=fence, source={"path": "C:/w/b.PcbDoc", "sha256": "aa"})


def _created(value):
    return sorted(st.ownership_index(value["managed_prefix"], r["id"]) for r in value["routes"])


def test_a_fence_refused_after_the_grid_undoes_the_grid_by_ownership_index(monkeypatch):
    shield, fence, value = _shield_plan()
    calls = []
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    bridge = _guarded_bridge(calls, fence_error="VIA_FENCE_DRC_REGRESSION")
    with pytest.raises(st.StitchError, match="refused .*VIA_FENCE_DRC_REGRESSION.*grid write was undone.*DRC count 5 is not higher") as caught:
        st.host_apply(bridge, value)
    # the removal is bound to the grid state the fence rollback left (bb), carries the same guard, and deletes exactly the created indexes
    assert calls[-1] == ("pcb.routing.topology.apply", "bb", "touched", True)
    assert bridge.removed == _created(value)
    detail = caught.value.detail
    assert detail["status"] == "undone" and detail["scope_layers"] == ["Top Layer"] and detail["drc"] == {"pre_apply": 5, "after_undo": 5}
    assert detail["scope_sha256"]["pre_apply"] == detail["scope_sha256"]["after_undo"] and detail["removed_ownership_indexes"] == _created(value)
    assert detail["reread"] == {"owned": len(value["routes"]), "created": len(value["routes"]), "missing": 0, "ambiguous": 0, "unexpected": 0}
    fence_only = st.plan(applied(geometry(), value), shield, owned=owned_from(value), fence=fence, source={"path": "C:/w/b.PcbDoc", "sha256": "aa"})
    with pytest.raises(RuntimeError, match="VIA_FENCE_DRC_REGRESSION"):  # nothing applied before: the native refusal as is
        st.host_apply(_guarded_bridge([], fence_error="VIA_FENCE_DRC_REGRESSION"), fence_only)


def test_a_large_grid_is_undone_although_its_unique_ids_did_not_survive_the_save(monkeypatch):
    """STITCH5 proof c: 311 grid vias, the create rows' unique ids were not on the reopened board, removal by id was
    refused ROUTE_REMOVE_ID_NOT_OWNED -> PARTIAL_APPLY. The re-read by ownership index undoes the grid at any size."""
    _, _, value = _shield_plan(pitch_mm=0.5)
    assert len(value["routes"]) > 100
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    refusal = _job_error("VIA_FENCE_ROLLED_BACK", "VIA_FENCE_DRC_REGRESSION", message="Via fence write failed; original restored.")
    bridge = _guarded_bridge([], fence_error=refusal)
    with pytest.raises(st.StitchError, match=f"VIA_FENCE_DRC_REGRESSION / VIA_FENCE_ROLLED_BACK.*grid write was undone \\({len(value['routes'])} vias") as caught:
        st.host_apply(bridge, value)
    assert bridge.removed == _created(value) and caught.value.detail["status"] == "undone"
    assert caught.value.detail["fence_refusal"]["native_code"] == "VIA_FENCE_DRC_REGRESSION"


def test_a_failed_undo_reports_partial_apply_with_the_remove_hint(monkeypatch):
    _, _, value = _shield_plan()
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    hint = "etch pcb stitch remove C:/w/b.PcbDoc --net GND --prefix stitch-gnd"
    left = geometry()
    left["vias"] = [{"unique_id": "X", "net": "GND", "x_mm": 1.0, "y_mm": 1.0, "layers": ["Top Layer", "Bottom Layer"]}]
    with pytest.raises(st.StitchError, match="PARTIAL_APPLY.*touched-scope IR hash differs") as caught:
        st.host_apply(_guarded_bridge([], fence_error="refused", post=left), value)
    assert hint in str(caught.value) and caught.value.detail["status"] == "partial_apply"
    with pytest.raises(st.StitchError, match=r"PARTIAL_APPLY.*DRC count is higher .*\(5 -> 6\)"):
        st.host_apply(_guarded_bridge([], fence_error="refused", undo_drc_after=6), value)
    with pytest.raises(st.StitchError, match="grid write was undone.*DRC count 4 is not higher"):  # fewer violations: still undone
        st.host_apply(_guarded_bridge([], fence_error="refused", undo_drc_after=4), value)
    with pytest.raises(st.StitchError, match="PARTIAL_APPLY.*removal write was refused \\(ROUTING_DRC_REGRESSION\\)"):
        st.host_apply(_guarded_bridge([], fence_error="refused", undo_error="ROUTING_DRC_REGRESSION"), value)


def test_partial_apply_names_the_native_code_not_the_wrapper_message(monkeypatch):
    _, _, value = _shield_plan()
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    undo = _job_error("PCB_ROUTING_TOPOLOGY_ROLLED_BACK", "ROUTING_DRC_REGRESSION", {"added": [1, 2]})
    with pytest.raises(st.StitchError, match="removal write was refused \\(ROUTING_DRC_REGRESSION / PCB_ROUTING_TOPOLOGY_ROLLED_BACK: Native") as caught:
        st.host_apply(_guarded_bridge([], fence_error="refused", undo_error=undo), value)
    assert caught.value.detail["removal_error"]["native_code"] == "ROUTING_DRC_REGRESSION"


@pytest.mark.parametrize("edit, reason", [
    (lambda routes: routes[1:], "1 of .* created vias missing"),
    (lambda routes: routes + [dict(routes[0])], "1 ownership indexes ambiguous"),
    (lambda routes: routes + [{"family": "via", "ownership_index": 12345, "unique_id": None}], "1 unexpected owned under stitch-gnd"),
])
def test_a_reread_that_does_not_match_the_grid_write_removes_nothing(monkeypatch, edit, reason):
    _, _, value = _shield_plan()
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    calls = []
    bridge = _guarded_bridge(calls, fence_error="refused", reread=edit)
    with pytest.raises(st.StitchError, match=f"PARTIAL_APPLY.*re-read before the removal does not match.*{reason}"):
        st.host_apply(bridge, value)
    assert bridge.removed is None and [c[0] for c in calls] == ["pcb.routing.topology.apply", "pcb.via_fence.apply"]


def test_scope_hash_ignores_unique_ids_and_rows_off_the_touched_layers():
    a, b = geometry(), geometry()
    b["tracks"][0]["unique_id"] = "T9"
    assert st.scope_hash(a, {"Top Layer"}) == st.scope_hash(b, {"Top Layer"})
    b["polygons"][1]["pieces"] = []                     # Bottom Layer pour changed: outside a Top Layer scope
    assert st.scope_hash(a, {"Top Layer"}) == st.scope_hash(b, {"Top Layer"}) != st.scope_hash(b, {"Bottom Layer"})
    assert st.scope_layers(a, {"mode": "all"}) == {"Top Layer", "Bottom Layer"}


def test_cli_repour_flags_map_to_modes():
    import argparse
    assert st._cli_repour(argparse.Namespace()) == "touched"
    assert st._cli_repour(argparse.Namespace(no_repour=True, repour_all=False)) == "none"
    assert st._cli_repour(argparse.Namespace(no_repour=False, repour_all=True)) == "all"


def test_scope_hash_keys_pours_by_outline_net_layer_and_settings_not_by_their_fill():
    a, b = geometry(), geometry()
    poly = b["polygons"][0]                             # a repour regenerates the fill: other pieces, areas, state, ids
    poly["pieces"] = [{"unique_id": "P9", "area_mm2": 1.0, "contours": [ring(0.3, 0.3, 9.0, 9.0)]}]
    poly.update(piece_count=1, poured_area_mm2=1.0, bbox_mm=[0.3, 0.3, 9.0, 9.0], pour_state="needs_repour", poured=False,
                child_counts={"regions": 1, "tracks": 0, "arcs": 0, "other": 0}, unique_id="Q9")
    b["tracks"].append({"kind": "track", "skipped": "polygon_owned", "net": "GND", "layer": "Top Layer", "start_mm": [1, 1], "end_mm": [2, 1]})
    b["fills"].append({"kind": "fill", "owner": "polygon", "net": "GND", "layer": "Top Layer", "corners_mm": [[1, 1], [2, 2]]})
    assert st.scope_hash(a, {"Top Layer"}) == st.scope_hash(b, {"Top Layer"})
    for key, value in (("net", "VCC"), ("hatch_style", "hatched"), ("outline", {"segments": []}), ("shelved", True)):
        c = geometry()
        c["polygons"][0][key] = value                   # what the user defines still counts
        assert st.scope_hash(c, {"Top Layer"}) != st.scope_hash(a, {"Top Layer"}), key
    d = geometry()
    d["fills"].append({"kind": "fill", "owner": "free", "net": "GND", "layer": "Top Layer", "corners_mm": [[1, 1], [2, 2]]})
    assert st.scope_hash(d, {"Top Layer"}) != st.scope_hash(a, {"Top Layer"})   # free copper is not fill


def test_stale_pour_opt_in_reaches_only_the_routing_writes_and_the_receipt_shows_the_baseline(monkeypatch):
    # STITCH4 ruling: a repour that refreshes stale pours (DRC rows the write did not cause) is refused natively
    # (STALE_POUR_DRC_ROWS, rolled back) unless the caller opts in; the opt-in goes to the grid write and its undo only
    # (pcb.via_fence.apply has no repoured baseline), and the compact receipt shows repour.baseline.
    _, _, value = _shield_plan()
    seen = []

    class Bridge:
        def call(self, action, params):
            if action == "pcb.copper.inspect":          # compensation baseline read (grid + fence pending)
                return geometry()
            seen.append((action, params.get("allow_stale_pour_rows")))
            base = {"violations_before": 5, "violations_repoured": 182, "stale_pour_rows": 177, "stale_by_rule": {"Clearance": 177},
                    "repoured_count": 2}
            repour = {"mode": "touched", "repoured_count": 2, "repoured": [{"name": "GND_L2"}], "baseline": base}
            out = {"output_sha256": "bb", "changes": [{"op": "create"}], "repour": repour, "drc": {"before": 182, "after": 182}}
            return out if action == "pcb.routing.topology.apply" else {**out, "repour": {"mode": "touched", "repoured_count": 1}}
    monkeypatch.setattr(st, "_hash_of", lambda bridge, path: "aa")
    out = st.host_apply(Bridge(), value, allow_stale_pour_rows=True)
    assert seen == [("pcb.routing.topology.apply", True), ("pcb.via_fence.apply", None)]
    assert out["guard"]["allow_stale_pour_rows"] is True
    assert out["repour"]["baseline"] == {"violations_before": 5, "violations_repoured": 182, "stale_pour_rows": 177, "repoured_count": 2}
    seen.clear()
    st.host_apply(Bridge(), value)
    assert seen == [("pcb.routing.topology.apply", None), ("pcb.via_fence.apply", None)]   # default: no opt-in sent


def test_cli_stale_pour_flag_maps_to_the_opt_in():
    import argparse
    from etch_for_altium import etch_cli
    parser = etch_cli.build_parser()
    args = parser.parse_args(["pcb", "stitch", "apply", "--plan", "p.json", "--allow-stale-pour-rows"])
    assert st._cli_allow_stale(args) is True and st._cli_allow_stale(argparse.Namespace()) is False


def split_at(contours, s):
    """A rectangular pour (outer + rectangular holes) cut by Altium's tiling along the vertical seam x = s: holes on one
    side stay holes of that tile, a hole the seam runs through becomes a notch in both tiles' outer contours."""
    (x1, y1), _, (x2, y2), _ = next(c for c in contours if not c["hole"])["points_mm"]
    holes = [c["points_mm"] for c in contours if c["hole"]]
    cut = sorted((h for h in holes if h[0][0] < s < h[2][0]), key=lambda h: h[0][1])
    left = [[x1, y1], [s, y1]]
    for h in cut:
        left += [[s, h[0][1]], [h[0][0], h[0][1]], [h[0][0], h[2][1]], [s, h[2][1]]]
    left += [[s, y2], [x1, y2]]
    right = [[s, y1], [x2, y1], [x2, y2], [s, y2]]
    for h in reversed(cut):
        right += [[s, h[2][1]], [h[2][0], h[2][1]], [h[2][0], h[0][1]], [s, h[0][1]]]
    return [{"contours": [{"hole": False, "points_mm": left}] + [{"hole": True, "points_mm": h} for h in holes if h[2][0] <= s]},
            {"contours": [{"hole": False, "points_mm": right}] + [{"hole": True, "points_mm": h} for h in holes if h[0][0] >= s]}]


def tiled_after_apply(seam=10.2):
    first = st.plan(geometry(), spec())
    after = applied(geometry(), first)
    for poly in after["polygons"]:
        poly["pieces"] = split_at(poly["pieces"][0]["contours"], seam)
    return first, after


def test_a_tile_seam_through_the_relief_voids_of_own_vias_still_replans_empty():
    # MixSig4L proof c: the repoured pour came back as 10.16 mm tiles; every own via whose relief void a seam crossed
    # (74 of 311) was planned for deletion because the cut void is a notch in two tiles, not a hole.
    first, after = tiled_after_apply()
    assert any(v["x_mm"] == pytest.approx(10.0) for v in first["vias"])
    second = st.plan(after, spec(), owned=owned_from(first))
    assert second["empty"] and second["counts"]["keep"] == first["counts"]["desired"]
    assert [r["id"] for r in second["routes"]] == [r["id"] for r in first["routes"]]


def test_a_real_void_cut_by_a_seam_stays_a_void():
    geo = geometry()
    for poly in geo["polygons"]:          # the SIG track void (y 9.5..10.5) runs through the seam: notch in both tiles
        poly["pieces"] = split_at(poly["pieces"][0]["contours"], 10.2)
    tiled, whole = st.plan(geo, spec()), st.plan(geometry(), spec())
    assert [v["id"] for v in tiled["vias"]] == [v["id"] for v in whole["vias"]]
    assert not any(v["y_mm"] == pytest.approx(10.0) for v in tiled["vias"])


def test_own_vias_whose_tile_is_gone_are_still_deleted():
    first, after = tiled_after_apply()
    after["polygons"][1]["pieces"] = after["polygons"][1]["pieces"][:1]      # Bottom Layer: only the left tile poured
    second = st.plan(after, spec(), owned=owned_from(first))
    gone = {(v["x_mm"], v["y_mm"]) for v in first["vias"]} - {(v["x_mm"], v["y_mm"]) for v in second["vias"]}
    assert gone and all(x >= 10.0 for x, _ in gone) and second["counts"]["create"] == 0


def test_cli_and_mcp_stitch_error_carry_the_detail(monkeypatch, capsys):
    """STITCH-ERR-DETAIL: the undone/PARTIAL_APPLY detail (status, fence_refusal, grid_backup, DRC) reaches the CLI
    envelope and the MCP reply, not only code + message."""
    from etch_for_altium import etch_cli, mcp_server
    error = st.StitchError("the fence write was refused (VIA_FENCE_DRC_REGRESSION); the grid write was undone")
    error.detail = {"status": "undone", "fence_refusal": {"code": "PCB_VIA_FENCE_ROLLED_BACK", "native_code": "VIA_FENCE_DRC_REGRESSION",
                                                          "message": "m"}, "grid_backup": "b1", "drc": {"pre_apply": 224, "after_undo": 224}}

    def boom(args, bridge):
        raise error
    monkeypatch.setattr(st, "run", boom)
    monkeypatch.setenv("ETCH_ERRORS", "json")
    assert etch_cli.main(["pcb", "stitch", "apply", "--plan", "p.json"]) == 2
    err = capsys.readouterr().err
    envelope = json.loads(err[err.index("{"):])["error"]
    assert envelope["code"] == "STITCH_STITCHERROR" and envelope["details"] == error.detail
    reply = mcp_server._cli_result(2, "", err)
    assert reply["error"]["details"]["status"] == "undone" and reply["error"]["details"]["grid_backup"] == "b1"
    assert reply["error"]["details"]["fence_refusal"]["native_code"] == "VIA_FENCE_DRC_REGRESSION"


def test_fence_site_check_counts_mask_sliver_against_board_vias_by_geometry():
    """STITCH-SLIVER-SITECHECK: the per-site mask-sliver check of pcb.via_fence also measures the round mask openings of a
    board via (the grid vias written earlier in the same stitch apply), since Altium's pair ActualCheck missed them live."""
    import re
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/PcbRouteAuxActions.cs").read_text(encoding="utf-8")
    plan = source[source.index("static FencePlan[] PlanFences("):]
    mask = plan[plan.index("var mask = drilled."):plan.index('return "mask_sliver "')]
    assert "SliverByGeometry(board, p, at, spec.DiameterNm, solid.Copper.Primitive)" in mask
    conflict = source[source.index("static string? SiteConflict("):source.index("static string[] PlaneNets(")]
    assert "SliverGapViolates(d, " in conflict
    body = re.search(r"static bool SliverGapViolates\(([^)]*)\)\s*\{(.*?)\n    \}", source, re.S)
    assert body and "gap > 0 && gap < minSliver" in body.group(2) and "centreDistance - openingA - openingB" in body.group(2)


def test_fence_sliver_mask_opening_honours_disabled_rule_and_via_override():
    """STITCH-D3: the fence sliver check reads the SolderMaskExpansion rule whether or not its DRC is enabled (mask rules
    usually are not), and a board via's own mask (manual expansion, no mask, from hole edge) overrides the rule."""
    import re
    from pathlib import Path
    native = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    helper = (native / "PcbRoutingHelperActions.cs").read_text(encoding="utf-8")
    rule = helper[helper.index("static double MaskExpansion("):helper.index("static double Sliver(")]
    assert "eRule_SolderMaskExpansion" in rule and "DRCEnabled" not in rule
    source = (native / "PcbRouteAuxActions.cs").read_text(encoding="utf-8")
    core = re.search(r"internal static double MaskOpeningRadius\(([^)]*)\)\s*(?:=>|\{)(.*?);\n", source, re.S)
    assert core, "pure MaskOpeningRadius core missing"
    body = core.group(2)
    assert '"none"' in body and "-1" in body and "fromHoleEdge ? holeNm : diameterNm" in body and '"manual" ? manualNm : ruleNm' in body
    reader = source[source.index("static double ViaMaskOpening("):]
    reader = reader[:reader.index("\n    }\n")]
    for token in ("GetState_SolderMaskExpansionMode(", "eMaskExpansionMode_Manual", "eMaskExpansionMode_NoMask",
                  "GetState_SolderMaskExpansion()", "GetState_SolderMaskExpansionFromHoleEdge()", "MaskExpansion(board, via)"):
        assert token in reader, token
    sliver = re.search(r"static bool SliverGapViolates\(([^)]*)\)\s*\{(.*?)\n    \}", source, re.S).group(2)
    assert "openingA < 0 || openingB < 0" in sliver
    geometry = source[source.index("static bool SliverByGeometry("):source.index("static string[] PlaneNets(")]
    conflict = source[source.index("static string? SiteConflict("):source.index("static bool SliverByGeometry(")]
    assert "ViaMaskOpening(board, other, " in geometry and "+ MaskExpansion(" not in geometry
    assert "ViaMaskOpening(board, probe, " in conflict and "+ MaskExpansion(" not in conflict


def test_fence_sliver_checks_sites_of_the_same_generator():
    """STITCH-D4: the 3 live MinimumSolderMaskSliver rows (6.554 / 6.89 / 8.918 mil, fence f4/f5) were pairs of sites of the
    SAME fence generator at segment joints (0.75-0.85 mm apart, gap below the 10 mil rule). SiteConflict skipped every
    same-generator pair, so it must check hole-to-hole and the mask sliver for them too (only the merge test is cross-generator)."""
    import re
    from pathlib import Path
    native = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    source = (native / "PcbRouteAuxActions.cs").read_text(encoding="utf-8")
    conflict = source[source.index("static string? SiteConflict("):source.index("static bool SliverByGeometry(")]
    assert not re.search(r"if \(ReferenceEquals\(other\.Spec, spec\)\)\s*continue;", conflict), "same-generator pairs skipped"
    same = conflict.index("ReferenceEquals(other.Spec, spec)")
    assert same < conflict.index('"merged "') < conflict.index('"hole_to_hole site "') < conflict.index('"mask_sliver site "')
    assert "SliverGapViolates(d, " in conflict
    plan = source[source.index("static FencePlan[] PlanFences("):source.index("static object FenceRow(FencePlan plan) =>")]
    assert plan.index("SiteConflict(board, p, spec, at, accepted") < plan.index("accepted.Add((at.X, at.Y, spec, probe!))")


def test_fence_joint_site_moves_its_neighbour_along_the_path_instead_of_dropping_it():
    """STITCH-MOVE: a same-generator joint pair that fails hole-to-hole or the mask sliver keeps the earlier (joint) site and moves
    the neighbour along its path by the smallest shift (within 0.25 pitch) that passes every site check; it is dropped only if no
    shifted position passes. The plan reports the moves (count + reason). Shifts depend only on the board and the accepted sites
    of this plan (owned vias are no obstacle), so a re-plan computes the same moved positions."""
    import re
    from pathlib import Path
    native = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    source = (native / "PcbRouteAuxActions.cs").read_text(encoding="utf-8")
    joint = source[source.index("static bool JointConflict("):source.index("static string? SiteConflict(")]
    assert '"hole_to_hole site " + spec.Id' in joint and '"mask_sliver site " + spec.Id' in joint
    shifts = joint[joint.index("JointShifts("):]
    assert "0.25 * pitchNm" in shifts and "for (var k = 1; k <= Steps; k++)" in shifts
    assert shifts.index("yield return away * shift;") < shifts.index("yield return -away * shift;")
    plan = source[source.index("static FencePlan[] PlanFences("):source.index("static object FenceRow(FencePlan plan) =>")]
    check = plan[plan.index("string? Check((double X, double Y) at"):plan.index("foreach (var candidate in candidates)")]
    for reason in ('"outside_board"', '"board_outline"', '"no_net_contact"', '"clearance "', '"hole_to_hole "', '"mask_sliver "', "SiteConflict("):
        assert reason in check, reason
    loop = plan[plan.index("foreach (var candidate in candidates)"):]
    assert loop.index("JointConflict(why, spec)") < loop.index("JointShifts(spec.PitchNm") < loop.index("onPath(to)") \
        < loop.index("Check(to, out var shifted) is not null") < loop.index("moved[reason]") < loop.index("Skip(why, at)")
    assert re.search(r"var foreign = objects\.Where\(value => !\(PcbBoardFinishActions\.IsVia\(value\) && PcbTopologyActions\.IsOwnedBy\(value, prefix\)\)\)", plan)
    assert source.count("moved = plan.Moved, moved_count = plan.Moved.Values.Sum(), moved_sample = plan.MovedSample,") == 2
    candidates = source[source.index("FenceCandidates(PCB.IPCB_Board board"):source.index("static JsonElement FenceViaProps(")]
    assert candidates.count("onPath = p =>") == 2 and "dx / len, dy / len" in candidates


def test_fence_site_copper_gap_to_accepted_sites_and_board_vias_any_net():
    """STITCH-MOVE3 (ruling main 20:39): live par6 the planner moved two sites of one fence to x=21.9 mm, y 15.725 / 16.325 mm:
    centre distance 0.600 mm with 0.6 mm vias, so the copper touched; the mask openings merged (no sliver) and the holes passed,
    and Altium flagged the same-net pair (DRC 224 -> 226). A site (new or moved) is accepted only if its copper edge-to-edge gap
    to EVERY accepted site and board via, any net, is at least the pair's clearance rule gap (else the board minimum), checked
    inside the per-site Check so every shifted position is re-checked."""
    import re
    from pathlib import Path
    native = Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin"
    source = (native / "PcbRouteAuxActions.cs").read_text(encoding="utf-8")
    m = re.search(r"internal static bool CopperGapViolates\(double centreDistance, double diameterA, double diameterB, double requiredGap\) =>\s*(.*?);\n", source, re.S)
    assert m, "CopperGapViolates missing"
    expr = m.group(1).replace("Math.Max", "max").replace("/ 2.0", "/ 2.0")

    def violates(d, a, b, gap):
        return eval(expr, {"max": max}, {"centreDistance": d, "diameterA": a, "diameterB": b, "requiredGap": gap})
    mm = 1_000_000
    d = round(((21.9 - 21.9) ** 2 + (16.325 - 15.725) ** 2) ** 0.5 * mm)
    assert d == 600_000
    assert violates(d, 0.6 * mm, 0.6 * mm, 0.127 * mm)   # the live pair: touching copper
    assert violates(d, 0.6 * mm, 0.6 * mm, 0)            # touching fails even without a rule gap
    assert not violates(d + 0.2 * mm, 0.6 * mm, 0.6 * mm, 0.127 * mm)
    assert violates(0.7 * mm, 0.6 * mm, 0.6 * mm, 0.127 * mm)  # 0.1 mm gap < 0.127 mm rule
    pair = source[source.index("static double PairClearance("):source.index("static double BoardMinimumClearance(")]
    assert "Internal_FindDominantRuleForObjectPair(probe, other, (int)clearance)" in pair and "GetState_DRCEnabled()" in pair and ": boardMinimum" in pair
    conflict = source[source.index("static string? SiteConflict("):source.index("static bool SliverByGeometry(")]
    gap = conflict.index('"copper_gap site "')
    assert conflict.index('"merged "') < gap and "CopperGapViolates(d, spec.DiameterNm, other.Spec.DiameterNm, PairClearance(" in conflict
    # any net: the copper-gap test is not behind a net or generator filter
    assert not re.search(r"Eq\(other\.Spec\.Net, spec\.Net\)[^\n]*CopperGapViolates", conflict)
    plan = source[source.index("static FencePlan[] PlanFences("):source.index("static object FenceRow(FencePlan plan) =>")]
    assert "var boardMinimum = BoardMinimumClearance(board, clearance);" in plan
    assert 'var vias = all.Where(s => s.Copper.Kind == "via").ToArray();' in plan
    check = plan[plan.index("string? Check((double X, double Y) at"):plan.index("foreach (var candidate in candidates)")]
    assert check.index('"copper_gap "') < check.index("SiteConflict(board, p, spec, at, accepted, clearance, holeToHole, sliver, boardMinimum)")
    assert '"copper_gap site " + spec.Id' in source[source.index("static bool JointConflict("):source.index("internal static IEnumerable<double> JointShifts(")]
