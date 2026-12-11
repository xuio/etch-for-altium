"""ROUTE-KEEP1: compile_routes(..., keep_input_copper=True) keeps the input copper of every net it solves in place:
the copper stays in the field (an obstacle for other nets, joinable by its own net), comes back unchanged in the
net's resource, and a new leg of another net that clashes with it is refused per edge (ROUTE-VERIFY1), never a
short. The default (off) keeps the replace semantics of ROUTE-DSL1B5."""
from __future__ import annotations

import json

from etch_for_altium import copper_check
from etch_for_altium.copper_ir import net_resource
from etch_for_altium.design.route import Placement, at, compile_routes, pad
from test_design_route_resolve import NM, _ctx
from test_design_route_verify import PADS, _routes

# N1 input copper: a stub from pad A.1 (2, 5) east to (7, 5); the run solves N1 again from the stub's end
STUB = {"kind": "track", "layer": "Top Layer", "width_nm": 200_000, "start_nm": [2 * NM, 5 * NM],
        "end_nm": [7 * NM, 5 * NM]}
# N1 input copper in the way of an N2 hand leg from C.1 (10, 8) east
POST = {"kind": "track", "layer": "Top Layer", "width_nm": 200_000, "start_nm": [15 * NM, 6 * NM],
        "end_nm": [15 * NM, 9 * NM]}


def _doc(*members):
    return {"resources": [net_resource("N1", list(members))]}


def _compile(build, copper, **kw):
    ctx = _ctx(PADS)
    r = _routes()
    build(r)
    return compile_routes(r, Placement.from_context(ctx), context=ctx, copper=copper, **kw)


def _members(ir, net):
    return next((res["members"] for res in ir["resources"] if res["net"] == net), [])


def _bad(ir, copper):
    rows = copper_check.check([*copper, {"resources": ir["resources"]}], [_ctx(PADS)])["rows"]
    return [r for r in rows if r["class"] in ("ShortCircuit", "Clearance")]


def _stub_build(r):
    r.path("N1", at("7mm", "5mm")).auto(pad("B.1"))


def test_kept_input_copper_is_emitted_unchanged_and_new_leg_joins_it():
    old = _doc(STUB)
    ir = _compile(_stub_build, (old,), keep_input_copper=True)
    assert "refused" not in ir and "open" not in ir
    kept = old["resources"][0]["members"]
    got = _members(ir, "N1")
    assert got[:len(kept)] == kept and len(got) > len(kept)  # input first, unchanged, then the new legs
    assert _bad(ir, ()) == []
    assert any("keep_input_copper" in n for n in ir["notes"])


def test_default_off_still_replaces_the_solved_nets_copper():
    old = _doc(STUB)
    ir = _compile(_stub_build, (old,))
    assert not any(m in _members(ir, "N1") for m in old["resources"][0]["members"])
    assert ir["open"][0]["net"] == "N1"  # the reply alone leaves A.1 apart: the caller must keep nothing
    off = _compile(_stub_build, (old,), keep_input_copper=False)
    assert json.dumps(off, sort_keys=True) == json.dumps(ir, sort_keys=True)


def test_kept_copper_in_the_way_of_a_new_leg_is_a_per_edge_refusal_not_a_short():
    old = _doc(POST)

    def build(r):
        r.path("N1", pad("A.1")).auto(pad("B.1"))
        r.path("N2", pad("C.1")).go("E", "7mm")
    ir = _compile(build, (old,), keep_input_copper=True)
    assert [(x["edge"], x["object"]) for x in ir["refused"]] == [("N2 path 1", "N1 track 0")]
    assert POST in _members(ir, "N1") and _members(ir, "N2") == []
    assert _bad(ir, ()) == []
    # default: N1's copper is replaced, so the same N2 leg passes (ROUTE-DSL1B5)
    assert "refused" not in _compile(build, (old,))


def test_keep_without_solved_nets_changes_nothing():
    old = _doc(POST)

    def build(r):
        r.path("N2", pad("C.1")).go("E", "3mm")
    on, off = (_compile(build, (old,), keep_input_copper=k) for k in (True, False))
    assert json.dumps(on, sort_keys=True) == json.dumps(off, sort_keys=True)
    assert [res["net"] for res in on["resources"]] == ["N2"]
