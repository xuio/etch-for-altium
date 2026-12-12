"""H256 route writer (offline): a managed pcb/route/* resource plans as one writable operation with a member delta,
and a part move's dependent copper comes from the pre/post-move pull diff of the moved pad nets only."""
from __future__ import annotations

from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium import route_writer
from etch_for_altium.design_merkle import build_bundle
from etch_for_altium.design_plan import approval_request, build_pcb_plan
from etch_for_altium.pcb_mirror import _resource, project
from test_stackup_layer_in_use import MIGRATION, _snapshot

ROUTE = "pcb/route/n-gnd"


def seg(sid: str, a: list[int], b: list[int], net: str = "n-gnd") -> dict:
    return {"id": sid, "kind": "track", "layer": "Top Layer", "net_address": "pcb/net/" + net,
            "start_nm": a, "end_nm": b, "width_nm": 250000}


def route(net: str, *segments: dict, ownership: str = "observe") -> dict:
    return {"schema": route_writer.ROUTE_SCHEMA, "version": "2.0.0", "address": "pcb/route/" + net,
            "connection_address": "pcb/connection/" + net, "ownership": ownership, "segments": list(segments),
            "derived_tuning": None}


def net(name: str) -> dict:
    return _resource("pcb/net/" + name, "net", {"net_name": name, "aliases": [], "endpoint_addresses": [],
                     "predecessor_addresses": [], "successor_addresses": []}, "IPCB_Net", {})


def plan(tmp_path: Path, observed_routes: list[dict], desired_routes: list[dict], nets: tuple[str, ...] = ()) -> dict:
    source = project(_snapshot(None))["bundle_input"]
    source["collections"]["routes"] = observed_routes
    if nets:
        source["collections"]["nets"] = [net(name) for name in nets]
    build_bundle(source, tmp_path / "observed")
    build_bundle(route_writer.carry(source, desired_routes), tmp_path / "desired")
    request = approval_request(build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION))
    return build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION, request["approvals"])


def test_a_managed_route_change_is_one_writable_operation_with_its_member_delta(tmp_path: Path):
    # Before ROUTEW1: the segment change was invisible (changes = /ownership only) and the op was blocked
    # ADOPT_NOT_STORABLE for resource_type="" (ROUTE_GEOMETRY_OBSERVED, no write path).
    result = plan(tmp_path, [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))],
                  [route("n-gnd", seg("s1", [0, 0], [2_000_000, 0]), ownership="managed")])
    assert result["blockers"] == []
    (op,) = result["operations"]
    assert (op["address"], op["action"], op["risk"]) == (ROUTE, "update", "electrical-risk")
    assert op["changes"] == [{"path": "/segments", "before": 1, "after": 1, "removed": 1, "added": 1}]
    assert op["route_delta"]["modified"] == ["s1"]
    assert [m["end_nm"] for m in op["route_delta"]["add_members"]] == [[2_000_000, 0]]
    assert "id" not in op["route_delta"]["remove_members"][0]


def test_a_route_marked_managed_without_a_geometry_change_is_no_op(tmp_path: Path):
    rows = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    managed = [dict(deepcopy(rows[0]), ownership="managed")]
    assert plan(tmp_path, rows, managed)["operations"] == []


def test_dependent_copper_comes_from_the_pull_diff_of_moved_pad_nets_only():
    before = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0])), route("n-vcc", seg("v1", [0, 5], [9, 5], "n-vcc"))]
    after = [route("n-gnd", seg("s9", [0, 0], [500_000, 0]), seg("s10", [500_000, 0], [1_000_000, 0])), before[1]]
    (carried,) = route_writer.dependent_copper(before, after, {"pcb/net/n-gnd"})
    assert carried["ownership"] == "managed" and carried["address"] == ROUTE
    with pytest.raises(route_writer.RouteWriteError) as refused:
        route_writer.dependent_copper(before, after, {"pcb/net/n-vcc"})
    assert refused.value.code == "ROUTE_CHANGE_UNRELATED"


def test_a_move_with_dragged_copper_is_one_change_set(tmp_path: Path):
    before = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    after = [route("n-gnd", seg("s1", [0, 0], [1_200_000, 0]))]
    result = plan(tmp_path, before, route_writer.dependent_copper(before, after, {"pcb/net/n-gnd"}))
    assert [op["address"] for op in result["operations"]] == [ROUTE] and result["blockers"] == []


def test_the_csharp_planner_gives_the_same_route_operation_and_member_order(tmp_path: Path):
    # Parity (ROUTEW1B): DesignPlanCore + RouteWriterCore must plan the route op as design_plan + route_writer do,
    # member order included: "+" (net "+3V3", user layer "+Mid") must not become \u002B, which sorts after "T".
    import json
    import subprocess
    from test_stackup_layer_in_use import ROOT
    cli = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
    if not cli.exists():
        pytest.skip("ProviderDataCli not built")
    def p3(sid: str, a: list, b: list, width) -> dict:
        return {**seg(sid, a, b, "+3V3"), "width_nm": width}
    via = {"id": "v1", "kind": "via", "net_address": "pcb/net/+3V3", "at_nm": [5, 5], "hole_nm": 200000, "layers": ["Top Layer", "Bottom Layer"]}
    observed = [route("+3V3", p3("s1", [0, 0], [10, 0], 250000), p3("s2", [10, 0], [10, 10], 150), via)]
    desired = [route("+3V3", p3("s1", [0, 0], [20, 0], 250000), p3("s2", [10, 0], [10, 10], 150),
                     {**p3("s3", [20, 0], [20, 5], 200), "layer": "+Mid"}, p3("s4", [20, 0], [20, 5], 200),
                     {**via, "at_nm": [6, 5]}, ownership="managed")]
    # s3/s4 differ first at "layer" ("+Mid" vs "Top Layer"): an escaped "+" (\u002B) would sort s3 after s4.
    source = project(_snapshot(None))["bundle_input"]
    source["collections"]["routes"] = observed
    build_bundle(source, tmp_path / "observed")
    build_bundle(route_writer.carry(source, desired), tmp_path / "desired")
    python = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)
    result = subprocess.run(["dotnet", str(cli), "plan-design-pcb",
                             "--desired-manifest", str(tmp_path / "desired/manifest.json"), "--desired-objects", str(tmp_path / "desired"),
                             "--observed-manifest", str(tmp_path / "observed/manifest.json"), "--observed-objects", str(tmp_path / "observed"),
                             "--migration-fingerprint", MIGRATION, "--output", str(tmp_path / "cs-plan.json")],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    csharp = json.loads((tmp_path / "cs-plan.json").read_text())
    pick = lambda plan: [{k: op.get(k) for k in ("address", "action", "risk", "changes", "route_delta")}
                         for op in plan["operations"] if op["address"].startswith("pcb/route/")]
    (op,) = pick(python)
    assert op["route_delta"]["modified"] == ["s1", "v1"]
    assert len(op["route_delta"]["add_members"]) == 4 and len(op["route_delta"]["remove_members"]) == 2
    assert pick(csharp) == pick(python)
    assert json.dumps(pick(csharp)) == json.dumps(pick(python))  # member order, not only set equality
    # ROUTEW1G: both twins block the member apply would refuse (the via has no unit-suffixed sizes) with one code.
    codes = lambda plan: [(b["address"], b.get("code")) for b in plan["blockers"]]
    assert codes(csharp) == codes(python)
    assert ("pcb/route/+3V3", "ROUTE_MEMBER_INVALID") in codes(python)


# ROUTEW1D (ruling Flag 3): board place takes the dependent copper from the placement file (declared), not a pull.
def test_declared_copper_replaces_only_declared_moved_net_routes():
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0])), route("n-vcc", seg("v1", [0, 5], [9, 5], "n-vcc"))]
    declared = [{"address": ROUTE, "segments": [seg("s1", [0, 0], [1_200_000, 0])]},
                {"address": "pcb/route/n-sig", "segments": [seg("x1", [0, 9], [5, 9], "n-sig")]}]
    carried = route_writer.declared_copper(observed, declared, {"pcb/net/n-gnd", "pcb/net/n-sig"})
    assert [r["address"] for r in carried] == [ROUTE, "pcb/route/n-sig"]
    assert all(r["ownership"] == "managed" for r in carried)
    assert carried[0]["connection_address"] == "pcb/connection/n-gnd"  # observed fields kept, segments replaced
    assert carried[1]["schema"] == route_writer.ROUTE_SCHEMA  # a net without observed copper gets a new route
    assert route_writer.declared_copper(observed, [{"address": ROUTE, "segments": observed[0]["segments"]}],
                                        {"pcb/net/n-gnd"}) == []  # unchanged copper is not carried


@pytest.mark.parametrize("declared, code", [
    ([{"address": "pcb/route/n-vcc", "segments": [seg("v1", [0, 5], [19, 5], "n-vcc")]}], "ROUTE_CHANGE_UNRELATED"),
    ([{"address": "pcb/net/n-gnd", "segments": []}], "ROUTE_DECLARED_INVALID"),
    ([{"address": ROUTE}], "ROUTE_DECLARED_INVALID"),
    ([{"address": ROUTE, "segments": []}, {"address": ROUTE, "segments": []}], "ROUTE_DECLARED_INVALID"),
    ([{"address": ROUTE, "segments": [{"kind": "pad"}]}], "ROUTE_SEGMENT_KIND_INVALID"),
])
def test_declared_copper_refusals(declared, code):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0])), route("n-vcc", seg("v1", [0, 5], [9, 5], "n-vcc"))]
    with pytest.raises(route_writer.RouteWriteError) as refused:
        route_writer.declared_copper(observed, declared, {"pcb/net/n-gnd"})
    assert refused.value.code == code


def test_carry_accepts_board_place_flat_collections(tmp_path: Path):
    before = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0])), route("n-vcc", seg("v1", [0, 5], [9, 5], "n-vcc"))]
    source = project(_snapshot(None))["bundle_input"]
    source["collections"]["routes"] = before
    flat = route_writer.carry(source["collections"], route_writer.declared_copper(
        before, [{"address": ROUTE, "segments": [seg("s1", [0, 0], [1_200_000, 0])]}], {"pcb/net/n-gnd"}))
    assert "collections" not in flat and [r["ownership"] for r in flat["routes"]] == ["managed", "observe"]
    assert route_writer.carry({"collections": {"routes": before}}, [])["collections"]["routes"] == before
    build_bundle(source, tmp_path / "observed")
    build_bundle({**source, "collections": flat}, tmp_path / "desired")
    request = approval_request(build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION))
    result = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION, request["approvals"])
    assert [op["address"] for op in result["operations"]] == [ROUTE] and result["blockers"] == []


# ROUTEW1G (review routew1 MEDIUM-1/2/4; ruling: anything apply would refuse is a plan blocker).
def _blocker_codes(result: dict) -> list:
    return [b.get("code") for b in result["blockers"] if b["address"].startswith("pcb/route/")]


@pytest.mark.parametrize("member_net, moved, code", [
    ("n-vcc", {"pcb/net/n-gnd"}, "ROUTE_CHANGE_UNRELATED"),  # a member on a net no moved pad touches
    ("n-vcc", {"pcb/net/n-gnd", "pcb/net/n-vcc"}, "ROUTE_DECLARED_INVALID"),  # moved, but not the route's own net
])
def test_declared_copper_checks_each_members_own_net(member_net, moved, code):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    declared = [{"address": ROUTE, "segments": [seg("s1", [0, 0], [1_000_000, 0]), seg("s2", [0, 9], [5, 9], member_net)]}]
    with pytest.raises(route_writer.RouteWriteError) as refused:
        route_writer.declared_copper(observed, declared, moved)
    assert refused.value.code == code


def test_dependent_copper_checks_each_members_own_net():
    before = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    after = [route("n-gnd", seg("s1", [0, 0], [1_200_000, 0]), seg("s2", [0, 9], [5, 9], "n-vcc"))]
    with pytest.raises(route_writer.RouteWriteError) as refused:
        route_writer.dependent_copper(before, after, {"pcb/net/n-gnd"})
    assert refused.value.code == "ROUTE_CHANGE_UNRELATED"


def _unitless(segment: dict) -> dict:
    row = {k: v for k, v in segment.items() if not k.endswith("_nm")}
    return {**row, "start": segment["start_nm"], "end": segment["end_nm"], "width": segment["width_nm"]}


@pytest.mark.parametrize("bad", [
    lambda s: {k: v for k, v in s.items() if k != "net_address"},
    _unitless,
    lambda s: {**s, "width_nm": 250000.5},
    lambda s: {k: v for k, v in s.items() if k != "width_nm"},
])
def test_declared_copper_refuses_members_apply_cannot_write(bad):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    declared = [{"address": ROUTE, "segments": [bad(seg("s1", [0, 0], [1_000_000, 0]))]}]
    with pytest.raises(route_writer.RouteWriteError) as refused:
        route_writer.declared_copper(observed, declared, {"pcb/net/n-gnd"})
    assert refused.value.code == "ROUTE_DECLARED_INVALID"


@pytest.mark.parametrize("bad, code", [
    (lambda s: {k: v for k, v in s.items() if k != "net_address"}, "ROUTE_MEMBER_INVALID"),
    (lambda s: {**s, "net_address": "pcb/net/n-vcc"}, "ROUTE_MEMBER_INVALID"),
    (lambda s: {**s, "tent_top": "yes"}, "ROUTE_MEMBER_INVALID"),
])
def test_a_route_member_apply_would_refuse_is_a_plan_blocker(tmp_path: Path, bad, code):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    desired = [route("n-gnd", bad(seg("s1", [0, 0], [1_200_000, 0])), ownership="managed")]
    assert _blocker_codes(plan(tmp_path, observed, desired)) == [code]


def test_a_route_create_is_a_plan_blocker(tmp_path: Path):
    desired = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]), ownership="managed")]
    result = plan(tmp_path, [], desired)
    assert _blocker_codes(result) == ["ROUTE_OPERATION_UNSUPPORTED"]


def test_a_valid_route_update_has_no_blocker(tmp_path: Path):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    desired = [route("n-gnd", seg("s1", [0, 0], [1_200_000, 0]), ownership="managed")]
    assert _blocker_codes(plan(tmp_path, observed, desired)) == []


# ROUTEW1H (ruling main 01:21): the route's net must be a pcb/net/* resource of the desired bundle (apply resolves it
# for every route op, ROUTE_MEMBER_NET_UNKNOWN); a bundle with no pcb/net/* resources skips the check.
@pytest.mark.parametrize("nets, codes", [
    (("n-gnd",), []),
    (("n-gnd", "n-vcc"), []),
    (("n-vcc",), ["ROUTE_MEMBER_NET_UNKNOWN"]),
    ((), []),
])
def test_a_route_whose_net_is_not_in_the_desired_bundle_is_a_plan_blocker(tmp_path: Path, nets, codes):
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    desired = [route("n-gnd", seg("s1", [0, 0], [1_200_000, 0]), ownership="managed")]
    assert _blocker_codes(plan(tmp_path, observed, desired, nets)) == codes


def test_the_csharp_planner_blocks_an_unknown_route_net_with_the_same_code(tmp_path: Path):
    import json
    import subprocess
    from test_stackup_layer_in_use import ROOT
    cli = ROOT / "native/managed-plugin/tools/ProviderDataCli/bin/Release/net8.0/etch.dll"
    if not cli.exists():
        pytest.skip("ProviderDataCli not built")
    observed = [route("n-gnd", seg("s1", [0, 0], [1_000_000, 0]))]
    desired = [route("n-gnd", seg("s1", [0, 0], [1_200_000, 0]), ownership="managed")]
    for case, nets in (("unknown", ("n-vcc",)), ("known", ("n-gnd",)), ("none", ())):
        root = tmp_path / case
        source = project(_snapshot(None))["bundle_input"]
        source["collections"]["routes"] = observed
        if nets:
            source["collections"]["nets"] = [net(name) for name in nets]
        build_bundle(source, root / "observed")
        build_bundle(route_writer.carry(source, desired), root / "desired")
        python = build_pcb_plan(root / "desired", root / "observed", MIGRATION)
        result = subprocess.run(["dotnet", str(cli), "plan-design-pcb",
                                 "--desired-manifest", str(root / "desired/manifest.json"), "--desired-objects", str(root / "desired"),
                                 "--observed-manifest", str(root / "observed/manifest.json"), "--observed-objects", str(root / "observed"),
                                 "--migration-fingerprint", MIGRATION, "--output", str(root / "cs-plan.json")],
                                capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
        csharp = json.loads((root / "cs-plan.json").read_text())
        codes = lambda plan: [(b["address"], b.get("code")) for b in plan["blockers"] if b["address"].startswith("pcb/route/")]
        assert codes(csharp) == codes(python), case
        assert [code for _, code in codes(python) if code and code.startswith("ROUTE_")] == \
            (["ROUTE_MEMBER_NET_UNKNOWN"] if case == "unknown" else []), case
