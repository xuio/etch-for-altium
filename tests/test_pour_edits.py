"""POUR-WRITE1: a declared pour plan binds to a pulled bundle; plan creates/updates the polygon and the manager order,
and a pull after apply binds to no-change with an empty second plan (python + C# twin)."""
from __future__ import annotations

from copy import deepcopy

import pytest
import test_board_free_primitive_apply as fp
from test_board_free_primitive_apply import _COMPONENT, _SGGS, Twin, _ops, twin  # noqa: F401  (fixture)

from etch_for_altium.design.pours import MANAGER_ADDRESS, POUR_DEFAULTS, pour_address, pours_document
from etch_for_altium.pour_edits import PourBindError, bind_pours

MM = 1_000_000


def _doc(margin: int = MM, layer: str = "Bottom Layer", net: str = "GND") -> dict:
    a, b = margin, 20 * MM - margin
    return pours_document({"board": "B", "pours": [
        {"name": "GND_BOTTOM", "net": net, "layer": layer, "order": 1, "boundary_nm": [[a, a], [b, a], [b, b], [a, b]],
         "pour_settings": dict(POUR_DEFAULTS)}]})


def _applied(doc: dict, other: list[dict] | None = None) -> list[dict]:
    """The pulled snapshot rows of the declared pours as apply leaves them (etch unique id, pour index = order)."""
    rows = [{"name": p["spec"]["name"], "unique_id": "etch:" + p["address"], "semantic_key": p["spec"]["name"].lower(),
             "layer_id": 32, "layer_name": p["spec"]["layer_name"], "net_name": p["net_name"], "enabled": True,
             "locked": False, "shelved": False, "boundary": deepcopy(p["spec"]["boundary"]),
             "pour_settings": {**p["spec"]["pour_settings"], "pour_index": i}} for i, p in enumerate(doc["polygons"], 1)]
    return rows + (other or [])


def _bind(doc: dict):
    summary = {}

    def edit(collections):
        new, s = bind_pours(collections, doc)
        collections.clear()
        collections.update(new)
        summary.update(s)
    return edit, summary


GND_NET = [{"name": "GND", "unique_id": "", "endpoints": [{"component_key": _COMPONENT["correlation_key"], "pad": "1"}]}]


@pytest.fixture(autouse=True)
def _gnd_net(monkeypatch):
    """The free-primitive twin snapshot plus one GND net on U1 pad 1 (a pour needs a net resource)."""
    plain = fp._snapshot
    def snapshot(rows, components=None, *rest):
        return {**plain(rows, components, *rest), **({"nets": GND_NET} if components else {})}
    monkeypatch.setattr(fp, "_snapshot", snapshot)


def _pull(twin: Twin, polygons: list[dict] | None = None):
    return twin.pull([], components=[_COMPONENT], polygons=polygons, layers=_SGGS)


def test_a_declared_pour_is_created_then_the_second_plan_is_empty(twin: Twin):
    doc = _doc()
    observed = _pull(twin)
    edit, summary = _bind(doc)
    plan = twin.plan(twin.desired(observed, edit), observed)
    address = pour_address("GND_BOTTOM")
    assert summary["created"] == [address] and summary["status"] == "planned"
    assert _ops(plan) == {address: "create", MANAGER_ADDRESS: "create"}
    assert plan["blockers"] and all("approval" in b["reason"] for b in plan["blockers"])  # electrical-risk approval only
    after = _pull(twin, _applied(doc))
    edit, summary = _bind(doc)
    plan = twin.plan(twin.desired(after, edit), after)
    assert summary["status"] == "no-change" and summary["unchanged"] == [address]
    assert (plan["operations"], plan["blockers"]) == ([], [])


def test_a_margin_change_is_one_update_of_the_boundary(twin: Twin):
    after = _pull(twin, _applied(_doc()))
    edit, summary = _bind(_doc(margin=2 * MM))
    plan = twin.plan(twin.desired(after, edit), after)
    assert summary["updated"] == [pour_address("GND_BOTTOM")] and not summary["manager_changed"]
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(pour_address("GND_BOTTOM"), "update")]
    assert {c["path"].split("/")[2] for c in plan["operations"][0]["changes"]} == {"boundary"}


def test_an_undeclared_polygon_keeps_its_place_after_the_declared_pours(twin: Twin):
    other = {"name": "VCC_TOP", "unique_id": "ABCD0001", "semantic_key": "vcc-top", "layer_id": 1, "layer_name": "Top Layer",
             "net_name": "", "enabled": True, "locked": False, "shelved": False,
             "boundary": [[0, 0], [MM, 0], [MM, MM]], "pour_settings": {"pour_index": 1}}
    observed = _pull(twin, [other])
    collections = twin.collections(observed)
    before = deepcopy(collections)
    _, summary = bind_pours(collections, _doc())
    assert collections == before  # only read
    vcc = next(r["address"] for r in collections["polygons"] if r["resource_type"] == "polygon")
    assert summary["order"] == [pour_address("GND_BOTTOM"), vcc] and summary["manager_changed"]


@pytest.mark.parametrize("doc, code", [(_doc(net="NOPE"), "POUR_NET_UNKNOWN"), (_doc(layer="GND1"), "POUR_LAYER_INVALID"),
                                       ({"schema": "x"}, "POUR_PLAN_INVALID")])
def test_unbindable_pours_are_refused(twin: Twin, doc, code):
    observed = _pull(twin)
    with pytest.raises(PourBindError) as e:
        bind_pours(twin.collections(observed), doc)
    assert e.value.code == code


def test_the_written_desired_bundle_converges_on_the_pull_after_apply(twin: Twin):
    """The apply convergence check plans the desired bundle written at plan time against the re-export: a created
    pour and manager must carry the mirror's descriptive properties, or the second plan is not empty (POUR-WRITE1B4)."""
    doc = _doc()
    observed = _pull(twin)
    edit, _ = _bind(doc)
    desired = twin.desired(observed, edit)
    plan = twin.plan(desired, _pull(twin, _applied(doc)))
    assert (plan["operations"], plan["blockers"]) == ([], [])


# POUR-WRITE1C (H210 P2): a pour removed from source is removed only when the state file owns it.
def _hand(name: str, key: str) -> dict:
    return {"name": name, "unique_id": "", "semantic_key": key, "layer_id": 1, "layer_name": "Top Layer",
            "net_name": "", "enabled": True, "locked": False, "shelved": False,
            "boundary": [[0, 0], [MM, 0], [MM, MM]], "pour_settings": {"pour_index": 2}}


def test_pour_write1c_undeclared_owned_pour_is_removed_and_unowned_is_never_touched(twin: Twin):
    observed = _pull(twin, [_hand("OLD_POUR", "old-pour"), _hand("HAND", "hand")])
    collections = twin.collections(observed)
    by_name = {r["spec"]["name"]: r["address"] for r in collections["polygons"] if r["resource_type"] == "polygon"}
    out, summary = bind_pours(collections, _doc(), owned={by_name["OLD_POUR"]})
    left = {r["address"] for r in out["polygons"] if r["resource_type"] == "polygon"}
    assert summary["removed"] == [by_name["OLD_POUR"]] and by_name["OLD_POUR"] not in left and by_name["HAND"] in left
    assert by_name["OLD_POUR"] not in summary["order"] and summary["status"] == "planned"
    hand_before = next(r for r in collections["polygons"] if r["address"] == by_name["HAND"])
    assert next(r for r in out["polygons"] if r["address"] == by_name["HAND"]) == hand_before
    # without ownership nothing is removed (an unowned pour is never touched)
    _, plain = bind_pours(collections, _doc())
    assert plain["removed"] == []


def test_pour_write1c_rerun_after_removal_has_no_changes(twin: Twin):
    doc = _doc()
    after = _pull(twin, _applied(doc))
    _, summary = bind_pours(twin.collections(after), doc, owned={pour_address("GND_BOTTOM")})
    assert summary["status"] == "no-change" and summary["removed"] == []
