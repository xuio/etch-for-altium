"""POUR-WRITE1: a declared pour plan binds to a pulled bundle; plan creates/updates the polygon and the manager order,
and a pull after apply binds to no-change with an empty second plan (python + C# twin)."""
from __future__ import annotations

from copy import deepcopy
from pathlib import Path

import pytest
import test_board_free_primitive_apply as fp
from test_board_free_primitive_apply import _COMPONENT, _SGGS, Twin, _ops, twin  # noqa: F401  (fixture)

from etch_for_altium.design.pours import MANAGER_ADDRESS, POUR_DEFAULTS, pour_address, pours_document
from etch_for_altium.design_plan import build_pcb_plan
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


def _bind(doc: dict, owned: set[str] | frozenset[str] = frozenset()):
    summary = {}

    def edit(collections):
        new, s = bind_pours(collections, doc, owned=owned)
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
    edit, summary = _bind(doc, owned={address})  # the apply wrote the pour's state row (POUR-WRITE1D)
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


# POUR-WRITE1D (H220): pours made before the state file are adopted by source match. A declared pour the state does
# not own yet becomes owned on the next apply; unchanged, that apply is a state-only adopt. Old etch: ids are not read.
def _pulled_address(twin: Twin, observed, name: str) -> str:
    return next(r["address"] for r in twin.collections(observed)["polygons"] if r["spec"].get("name") == name)


def _no_stamp(doc: dict) -> list[dict]:
    return [{**row, "unique_id": ""} for row in _applied(doc)]


@pytest.mark.parametrize("rows", [_no_stamp, _applied], ids=["no-etch-id", "old-etch-id"])
def test_pour_write1d_unchanged_declared_pour_is_adopted_state_only(twin: Twin, rows):
    from etch_for_altium import project_state
    from etch_for_altium.design_merkle import read_collections
    from etch_for_altium.design_plan import _index, build_pcb_plan
    doc = _doc()
    observed = _pull(twin, rows(doc))
    address = _pulled_address(twin, observed, "GND_BOTTOM")
    _, summary = bind_pours(twin.collections(observed), doc)
    assert summary["adopted"] == [address] and summary["status"] == "planned"
    assert summary["created"] == summary["updated"] == summary["removed"] == []
    edit, _ = _bind(doc)
    desired = twin.desired(observed, edit)
    state = project_state.empty_state()
    plan = build_pcb_plan(desired, observed, fp.MIGRATION, state=state)
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(address, "adopt")]
    assert all(b["reason"] == "exact approval tuple is absent" for b in plan["blockers"])  # like any write
    assert plan["state"]["imported_in_memory"] == []
    after = project_state.after_apply(state, plan, _index(read_collections(observed / "manifest.json", observed)))
    assert project_state.owned(after, "polygon") == {address}


def test_pour_write1d_owned_unchanged_pour_is_no_change(twin: Twin):
    doc = _doc()
    observed = _pull(twin, _no_stamp(doc))
    _, summary = bind_pours(twin.collections(observed), doc, owned={_pulled_address(twin, observed, "GND_BOTTOM")})
    assert summary["adopted"] == [] and summary["status"] == "no-change"


def test_poursum1_native_grid_read_back_is_no_change_and_a_real_move_is_an_update(twin: Twin):
    """POURSUM1: bind_pours compares *_nm lengths on the native grid like the planner (design_plan._same_native_length);
    a sub-unit read-back difference is unchanged and keeps the observed values, a real outline change stays an update."""
    from etch_for_altium import project_state
    doc = _doc()
    rows = _no_stamp(doc)
    for row in rows:
        row["boundary"] = project_state._snap_native_lengths(row["boundary"], False)
        assert row["boundary"] != doc["polygons"][0]["spec"]["boundary"]
    observed = _pull(twin, rows)
    pulled = twin.collections(observed)
    address = _pulled_address(twin, observed, "GND_BOTTOM")
    out, summary = bind_pours(pulled, doc, owned={address})
    assert summary["updated"] == [] and summary["status"] == "no-change"
    kept = next(r for r in out["polygons"] if r["address"] == address)
    assert kept["spec"] == next(r for r in pulled["polygons"] if r["address"] == address)["spec"]
    _, moved = bind_pours(pulled, _doc(margin=2 * MM), owned={address})
    assert moved["updated"] == [address]


def test_pour_write1d_a_hand_pour_not_in_source_is_never_adopted(twin: Twin):
    observed = _pull(twin, _no_stamp(_doc()) + [_hand("HAND", "hand")])
    collections = twin.collections(observed)
    hand = next(r["address"] for r in collections["polygons"] if r["spec"].get("name") == "HAND")
    out, summary = bind_pours(collections, _doc())
    assert hand not in summary["adopted"]
    assert next(r for r in out["polygons"] if r["address"] == hand)["ownership"] == "observe"


def test_pour_write1d_the_writer_no_longer_stamps_etch_ids_on_created_polygons():
    """H220: ownership lives in the state file; a created polygon keeps Altium's own unique id (old ids stay untouched)."""
    from pathlib import Path
    source = (Path(__file__).resolve().parents[1] / "native/managed-plugin/src/Etch.Plugin/DesignPcbStateActions.cs").read_text()
    assert "polygon.SetState_UniqueID(" not in source


# POUR-WRITE1G (Flag 4, H215/H220): the pull mints polygon addresses; the state rows sit at the declared addresses.
# Ownership, adopt and removal bind pulled pours to rows by fingerprint first, then address (project_state
# .bind_polygons) in plan (bind_pours, overlay) and after_apply, in both twins.
def _doc2(margin_a: int = MM) -> dict:
    def pour(name, x0, x1, order, m=MM):
        return {"name": name, "net": "GND", "layer": "Bottom Layer", "order": order, "pour_settings": dict(POUR_DEFAULTS),
                "boundary_nm": [[x0 + m, m], [x1 - m, m], [x1 - m, 20 * MM - m], [x0 + m, 20 * MM - m]]}
    return pours_document({"board": "B", "pours": [pour("GND_TA", 0, 20 * MM, 1, margin_a), pour("GND_TB", 20 * MM, 40 * MM, 2)]})


def _hand_after(name: str, key: str) -> dict:
    """A hand pour as the board holds it after an apply: behind the declared pours (pour index 3), not sharing
    GND_TB's index 2 (two pours at one index is no board an apply leaves)."""
    return {**_hand(name, key), "pour_settings": {"pour_index": 3}}


def _only(doc: dict, name: str) -> dict:
    return {**doc, "polygons": [p for p in doc["polygons"] if p["spec"]["name"] == name],
            "polygon_manager": {**doc["polygon_manager"], "order": [pour_address(name)]}}


def _state_after_create(twin: Twin, observed) -> dict:
    """Rows as the 1F apply wrote them: at the declared address, fingerprint of the read-back (minted address)."""
    from etch_for_altium import project_state
    rows = [{"address": pour_address(r["spec"]["name"]), "resource_type": "polygon", "ownership": "managed", "native_id": None,
             "name": r["spec"]["name"], "last_applied_hash": "sha256:" + "0" * 64, "fingerprint": project_state.polygon_fingerprint(r)}
            for r in twin.collections(observed)["polygons"] if r.get("resource_type") == "polygon" and r["spec"].get("name", "").startswith("GND_T")]
    return project_state.validate({**project_state.empty_state(), "resources": sorted(rows, key=lambda r: r["address"]), "serial": 1})


def _after_apply_both(tmp: Path, state: dict, plan: dict, after, desired, before) -> dict:
    """The Python and the C# (ProviderDataCli --before-*) after_apply; asserts they agree."""
    import json
    from test_project_state import StateTwin
    from etch_for_altium import project_state
    python = project_state.after_apply(state, plan, StateTwin.index(after), desired=StateTwin.index(desired), before=StateTwin.index(before))
    state_path, plan_path, out = tmp / "g-state.json", tmp / "g-plan.json", tmp / "g-state-after.json"
    state_path.write_text(project_state.canonical(state))
    plan_path.write_text(json.dumps(plan))
    StateTwin(tmp, True)._cli("project-state-after-apply", "--state", state_path, "--plan", plan_path,
                              "--observed-manifest", after / "manifest.json", "--observed-objects", after,
                              "--desired-manifest", desired / "manifest.json", "--desired-objects", desired,
                              "--before-manifest", before / "manifest.json", "--before-objects", before, "--output", out)
    csharp = project_state.validate(json.loads(out.read_text()))
    # The C# twin writes the state file, which carries content_hash (AUTH2C); it must be the hash of its own body,
    # and the canonical bytes (hash included) must match the Python after_apply's.
    assert csharp["content_hash"] == project_state.state_hash(csharp)
    assert out.read_text() == project_state.canonical(python)
    return python


def _plan_both(tmp: Path, desired, observed, state: dict) -> dict:
    from test_project_state import StateTwin
    python = build_pcb_plan(desired, observed, fp.MIGRATION, state=state)
    (tmp / "cs").mkdir(exist_ok=True)
    csharp = StateTwin(tmp / "cs", True).plan(desired, observed, state)
    assert [(o["address"], o["action"]) for o in csharp["operations"]] == [(o["address"], o["action"]) for o in python["operations"]]
    return python


def test_pour_write1g_rerun_after_apply_binds_rows_by_fingerprint_and_plans_nothing(twin: Twin, tmp_path: Path):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc) + [_hand_after("HAND", "hand")])
    state = _state_after_create(twin, observed)
    _, summary = bind_pours(twin.collections(observed), doc, owned=project_state.rows(state, "polygon"))
    assert summary["status"] == "no-change" and summary["adopted"] == summary["removed"] == summary["created"] == []
    edit, _ = _bind(doc, owned=project_state.rows(state, "polygon"))
    plan = _plan_both(tmp_path, twin.desired(observed, edit), observed, state)
    assert plan["operations"] == []
    index, _ = project_state.overlay(StateTwin_index(observed), state)
    assert {r["spec"]["name"]: r["ownership"] for r in index.values() if r.get("resource_type") == "polygon"} == \
        {"GND_TA": "managed", "GND_TB": "managed", "HAND": "observe"}


def StateTwin_index(root) -> dict:
    from test_project_state import StateTwin
    return StateTwin.index(root)


def test_pour_write1g_drop_one_removes_only_that_pour_and_its_row(twin: Twin, tmp_path: Path):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc) + [_hand_after("HAND", "hand")])
    state = _state_after_create(twin, observed)
    tb, hand = _pulled_address(twin, observed, "GND_TB"), _pulled_address(twin, observed, "HAND")
    owned = project_state.rows(state, "polygon")
    out, summary = bind_pours(twin.collections(observed), _only(doc, "GND_TA"), owned=owned)
    assert summary["removed"] == [tb] and summary["adopted"] == summary["created"] == summary["updated"] == []
    assert next(r for r in out["polygons"] if r["address"] == hand)["ownership"] == "observe"
    edit, _ = _bind(_only(doc, "GND_TA"), owned=owned)
    desired = twin.desired(observed, edit)
    plan = _plan_both(tmp_path, desired, observed, state)
    assert [(o["address"], o["action"]) for o in plan["operations"] if o["action"] == "delete"] == [(tb, "delete")]
    after = _pull(twin, [r for r in _no_stamp(doc) if r["name"] != "GND_TB"] + [_hand_after("HAND", "hand")])
    written = _after_apply_both(tmp_path, state, plan, after, desired, observed)
    assert [r["address"] for r in written["resources"]] == [pour_address("GND_TA")]
    assert written["resources"][0]["fingerprint"] == next(r for r in state["resources"] if r["name"] == "GND_TA")["fingerprint"]


def test_pour_write1g_a_renamed_pour_stays_owned(twin: Twin):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc))
    state = _state_after_create(twin, observed)
    renamed = _pull(twin, [{**r, "name": "Polygon 7"} if r["name"] == "GND_TA" else r for r in _no_stamp(doc)])
    pulled = _pulled_address(twin, renamed, "Polygon 7")
    _, summary = bind_pours(twin.collections(renamed), doc, owned=project_state.rows(state, "polygon"))
    assert summary["updated"] == [pulled] and summary["created"] == summary["adopted"] == summary["removed"] == []


def test_pour_write1g_outline_change_updates_the_row_fingerprint_in_place(twin: Twin, tmp_path: Path):
    from etch_for_altium import project_state
    doc, moved = _doc2(), _doc2(margin_a=2 * MM)
    observed = _pull(twin, _no_stamp(doc))
    state = _state_after_create(twin, observed)
    ta = _pulled_address(twin, observed, "GND_TA")
    edit, summary = _bind(moved, owned=project_state.rows(state, "polygon"))
    desired = twin.desired(observed, edit)
    assert summary["updated"] == [ta] and summary["created"] == summary["removed"] == []
    plan = _plan_both(tmp_path, desired, observed, state)
    after = _pull(twin, _no_stamp(moved))
    written = _after_apply_both(tmp_path, state, plan, after, desired, observed)
    rows = {r["address"]: r for r in written["resources"]}
    assert sorted(rows) == sorted([pour_address("GND_TA"), pour_address("GND_TB")])
    new_ta = next(r for r in twin.collections(after)["polygons"] if r["spec"].get("name") == "GND_TA")
    assert rows[pour_address("GND_TA")]["fingerprint"] == project_state.polygon_fingerprint(new_ta)
    assert rows[pour_address("GND_TB")] == next(r for r in state["resources"] if r["name"] == "GND_TB")


def _renamed(doc: dict, old: str, new: str, moved: bool = True) -> dict:
    """``doc`` with pour ``old`` renamed ``new`` in the source, plus (``moved``) the source-side moved block."""
    out = deepcopy(doc)
    for p in out["polygons"]:
        if p["spec"]["name"] == old:
            p["spec"]["name"], p["address"] = new, pour_address(new)
    out["polygon_manager"]["order"] = [p["address"] for p in out["polygons"]]
    if moved:
        out["moved"] = [{"from": pour_address(old), "to": pour_address(new), "from_name": old, "to_name": new}]
    return out


def test_pour_moved1_rename_with_moved_is_one_move_and_no_create_or_remove(twin: Twin, tmp_path: Path):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc))
    state = _state_after_create(twin, observed)
    ta = _pulled_address(twin, observed, "GND_TA")
    plain = bind_pours(twin.collections(observed), _renamed(doc, "GND_TA", "GND_TOP", moved=False),
                       owned=project_state.rows(state, "polygon"))[1]
    assert len(plain["created"]) == 1 and plain["removed"] == [ta]  # without moved: create + remove
    renamed = _renamed(doc, "GND_TA", "GND_TOP")
    _, summary = bind_pours(twin.collections(observed), renamed, owned=project_state.rows(state, "polygon"))
    assert summary["moved"] == [{"from": pour_address("GND_TA"), "to": pour_address("GND_TOP")}]
    assert summary["created"] == summary["removed"] == summary["adopted"] == [] and summary["status"] == "planned"
    written = project_state.moved(state, summary["moved"])
    rows = {r["address"]: r for r in written["resources"]}
    old = next(r for r in state["resources"] if r["name"] == "GND_TA")
    assert sorted(rows) == sorted([pour_address("GND_TOP"), pour_address("GND_TB")]) and written["serial"] == state["serial"] + 1
    assert rows[pour_address("GND_TOP")] == {**old, "address": pour_address("GND_TOP")}
    # the rerun with the moved block still in the source: the move is a no-op, nothing else changes
    same = _pull(twin, [{**r, "name": "GND_TOP"} if r["name"] == "GND_TA" else r for r in _no_stamp(doc)])
    _, again = bind_pours(twin.collections(same), renamed, owned=project_state.rows(written, "polygon"))
    assert again["status"] == "no-change" and again["moved"] == [] and project_state.moved(written, summary["moved"]) == written


def test_pour_moved1_moved_from_an_unknown_address_is_refused(twin: Twin):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc))
    state = _state_after_create(twin, observed)
    bad = _renamed(doc, "GND_TA", "GND_TOP")
    bad["moved"][0]["from"] = pour_address("NEVER_THERE")
    with pytest.raises(PourBindError) as e:
        bind_pours(twin.collections(observed), bad, owned=project_state.rows(state, "polygon"))
    assert e.value.code == "POUR_MOVED_UNKNOWN"
    with pytest.raises(ValueError, match="POUR_MOVED_UNKNOWN"):
        project_state.moved(state, [{"from": pour_address("NEVER_THERE"), "to": pour_address("GND_TOP")}])


def test_pour_moved1_moved_from_a_still_declared_address_is_refused(twin: Twin):
    from etch_for_altium import project_state
    doc = _doc2()
    observed = _pull(twin, _no_stamp(doc))
    state = _state_after_create(twin, observed)
    bad = {**doc, "moved": [{"from": pour_address("GND_TA"), "to": pour_address("GND_TB")}]}
    with pytest.raises(PourBindError) as e:
        bind_pours(twin.collections(observed), bad, owned=project_state.rows(state, "polygon"))
    assert e.value.code == "POUR_MOVED_DECLARED"


def test_pour_moved1_board_moved_hook_compiles_into_the_pour_document():
    from etch_for_altium.design.core import DesignError
    from etch_for_altium.design.pours import Moved, Pour, compile_pours

    class B:
        def __init__(self, moves):
            self.moves = moves

        def pours(self):
            return [Pour("GND_TOP", net="GND", layer="Bottom Layer", order=1, polygon=[("0mm", "0mm"), ("1mm", "0mm"), ("1mm", "1mm")])]

        def moved(self):
            return self.moves

    ir, smap = compile_pours(B([Moved("GND_TA", "GND_TOP")]), {"board": "B", "header": {}, "netlist": []}, lambda s: "src")
    assert ir["pours_moved"] == [{"from": "GND_TA", "to": "GND_TOP"}] and "moved.GND_TA" in smap
    doc = pours_document({"board": "B", **ir})
    assert doc["moved"] == [{"from": pour_address("GND_TA"), "to": pour_address("GND_TOP"), "from_name": "GND_TA", "to_name": "GND_TOP"}]
    assert "moved" not in pours_document({"board": "B", "pours": ir["pours"]})
    for moves, code in (([Moved("GND_TOP", "GND_TA")], "POUR_MOVED_DECLARED"), ([Moved("X", "Y")], "POUR_MOVED_UNKNOWN")):
        with pytest.raises(DesignError) as e:
            compile_pours(B(moves), {"board": "B", "header": {}, "netlist": []}, lambda s: "src")
        assert [f["code"] for f in e.value.findings] == [code]


def test_polygon_apply_target_uses_the_observed_name_for_a_rename():
    """POUR-MOVED4: the Worker apply finds the native polygon of an update by its OBSERVED (pre-apply) name; looking
    it up by the desired name made a moved/renamed pour (GND_TA -> GND_TOP) a second native polygon."""
    from providerdata_cli import run_json
    desired = {"address": "pcb/polygon/82a9b4fcbbbc48486e69", "spec": {"name": "GND_TOP"}}
    observed = {"address": "pcb/polygon/82a9b4fcbbbc48486e69", "spec": {"name": "GND_TA"}}
    created = {"address": "pcb/polygon/90ccb2b75e52885f7dd0", "spec": {"name": "GND_TOP"}}
    out = run_json("polygon-apply-target", [{"desired": desired, "observed": observed}, {"desired": created, "observed": None}])
    assert out == [{"unique_id": "etch:pcb/polygon/82a9b4fcbbbc48486e69", "name": "GND_TA"},
                   {"unique_id": "etch:pcb/polygon/90ccb2b75e52885f7dd0", "name": "GND_TOP"}]


def test_apply_step_trace_names_the_failing_native_step():
    """POURCONV5 (ruling on AUTH1LIVE3): a design.pcb.apply that fails with a bare COM error ("Catastrophic failure
    (0x8000FFFF (E_UNEXPECTED))") names the step it was running: index, phase, resource address and native call, in
    the journal's failed_step and appended to the error text. Before any native step there is nothing to name."""
    from providerdata_cli import run_json
    com = "Catastrophic failure (0x8000FFFF (E_UNEXPECTED))"
    steps = [["transaction", None, "PCBServer.PreProcess"], ["ApplyPolygons", None, "ApplyPolygons"],
             ["polygon", "pcb/polygon/cef143756f96f280da51", "SetState_Segments[3]"]]
    out = run_json("apply-step-trace", {"steps": steps, "error": com, "setters": 0})
    assert out["failed_step"] == {"index": 3, "phase": "polygon", "address": "pcb/polygon/cef143756f96f280da51",
                                  "native_call": "SetState_Segments[3]", "setters_done": 0}
    assert out["error"] == com + " [apply step 3: polygon pcb/polygon/cef143756f96f280da51 SetState_Segments[3]]"
    none = run_json("apply-step-trace", {"steps": [], "error": com, "setters": 0})
    assert none == {"failed_step": None, "error": com}
