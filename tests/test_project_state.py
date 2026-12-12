"""OWN-1 (owner H165): design.pcb ownership of state-backed kinds (layer stack, room) lives in the project state file.

Both twins (Python project_state/design_plan and the C# ProviderData CLI) run every case.
"""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium import design_merkle, project_state
from etch_for_altium.design_merkle import VERSION as MIRROR_VERSION, build_bundle, read_collections
from etch_for_altium.design_plan import build_pcb_plan, converged_after_create
from etch_for_altium.pcb_mirror import _mint, project
from providerdata_cli import LAZY_CLI
from test_board_free_primitive_apply import MIGRATION, _SGGS, _TWO_LAYER, _snapshot

ROOMS = ("ROOM_A", "ROOM_B", "ROOM_C")


def _board(rooms: dict[str, str] | None = None, layers=None, x_nm: int = 0) -> dict:
    """A board with one component class per room name; `rooms` maps room name -> native UniqueID."""
    snapshot = _snapshot([], layers=layers or _TWO_LAYER)
    snapshot["classes"] = [{"name": name, "class_kind": "component", "members": [], "native_unique_id": f"CLS{index}"}
                           for index, name in enumerate(ROOMS)]
    snapshot["rooms"] = [{"name": name, "component_class_name": name, "native_unique_id": uid,
                          "boundary_nm": [[x_nm, 0], [x_nm + 10_000_000, 0], [x_nm + 10_000_000, 10_000_000], [x_nm, 10_000_000]],
                          "shape_kind": "rectangle", "rectangle_nm": [x_nm, 0, x_nm + 10_000_000, 10_000_000],
                          "constraint_layer_id": 74, "constraint_layer_name": "Component Layer", "confinement_style": 0,
                          "lock_components": False, "scope1": f"InComponentClass('{name}')", "scope2": "All", "priority": 1,
                          "enabled": True, "native_kind": "eRule_ConfinementConstraint", "native_storage": {}}
                         for name, uid in (rooms or {}).items()]
    return snapshot


class StateTwin:
    def __init__(self, tmp_path: Path, use_cli: bool):
        self.tmp, self.cli, self.count = tmp_path, use_cli, 0

    def _next(self, name: str) -> Path:
        self.count += 1
        return self.tmp / f"{self.count:02d}-{name}"

    def pull(self, snapshot: dict) -> Path:
        out = self._next("observed")
        if not self.cli:
            source = project(snapshot)["bundle_input"]
            build_bundle(source, out)
            (out / "source.json").write_text(json.dumps(source))
            return out
        path = self._next("snapshot.json")
        path.write_text(json.dumps(snapshot))
        self._cli("project-pcb-snapshot", "--snapshot", path, "--output", out)
        return out

    def _cli(self, *args) -> str:
        result = subprocess.run(["dotnet", str(LAZY_CLI), *map(str, args)], capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
        return result.stdout

    @staticmethod
    def index(root: Path) -> dict:
        return {row["address"]: row for rows in read_collections(root / "manifest.json", root).values() for row in rows}

    def desired(self, base: Path, edit) -> Path:
        out = self._next("desired")
        manifest = json.loads((base / "manifest.json").read_text())
        source = project(_board())["bundle_input"]
        source["native"], source["policy_hash"] = manifest["native"], manifest["policy_hash"]
        collections = deepcopy(read_collections(base / "manifest.json", base))
        edit(collections)
        source["collections"] = {name: rows for name, rows in collections.items() if rows}
        build_bundle(source, out)
        return out

    def plan(self, desired: Path, observed: Path, state: dict | None, import_state: bool = False) -> dict:
        """`state` None: no state file exists (B12: the first write), each twin loads the missing path itself."""
        state_path, out = self._next("state.json"), self._next("plan.json")
        if not self.cli:
            loaded = project_state.load(state_path) if state is None else state
            return build_pcb_plan(desired, observed, MIGRATION, state=loaded, import_state=import_state)
        if state is not None:
            state_path.write_text(project_state.canonical(state))
        self._cli("plan-design-pcb", "--desired-manifest", desired / "manifest.json", "--desired-objects", desired,
                  "--observed-manifest", observed / "manifest.json", "--observed-objects", observed,
                  "--migration-fingerprint", MIGRATION, "--state", state_path, "--output", out,
                  *(["--import-state", "true"] if import_state else []))
        return json.loads(out.read_text())

    def after_apply(self, state: dict | None, plan: dict, after: Path) -> dict:
        state_path, plan_path, out = self._next("state.json"), self._next("plan.json"), self._next("state-after.json")
        if not self.cli:
            loaded = project_state.load(state_path) if state is None else state
            written = project_state.after_apply(loaded, plan, self.index(after))
            project_state.write(out, written)
            return project_state.validate(json.loads(out.read_text()))
        if state is not None:
            state_path.write_text(project_state.canonical(state))
        plan_path.write_text(json.dumps(plan))
        self._cli("project-state-after-apply", "--state", state_path, "--plan", plan_path,
                  "--observed-manifest", after / "manifest.json", "--observed-objects", after, "--output", out)
        return project_state.validate(json.loads(out.read_text()))


@pytest.fixture(params=["python", "csharp"])
def twin(request, tmp_path: Path) -> StateTwin:
    return StateTwin(tmp_path, request.param == "csharp")


def _manage(kind: str, spec_from: Path | None = None):
    def edit(collections):
        source = StateTwin.index(spec_from) if spec_from is not None else {}
        for rows in collections.values():
            for row in rows:
                if row["resource_type"] == kind:
                    row["ownership"] = "managed"
                    if row["address"] in source:
                        row["spec"] = deepcopy(source[row["address"]]["spec"])
    return edit


def _no_adopt_blocker(plan: dict) -> bool:
    return not any("ADOPT_NOT_STORABLE" in row.get("reason", "") for row in plan["blockers"])


def test_a_managed_two_to_four_layer_stack_converges_with_the_state_file(twin: StateTwin):
    observed, written = twin.pull(_board(layers=_TWO_LAYER)), twin.pull(_board(layers=_SGGS))
    desired = twin.desired(observed, _manage("layer-stack", written))
    state = project_state.empty_state()
    first = twin.plan(desired, observed, state)
    assert [(op["address"], op["action"]) for op in first["operations"]] == [("pcb/layer-stack/physical", "update")]
    assert _no_adopt_blocker(first) and first["state"]["import_required"] is False
    state = twin.after_apply(state, first, written)
    assert [(row["address"], row["ownership"]) for row in state["resources"]] == [("pcb/layer-stack/physical", "managed")]
    assert state["serial"] == 1
    second = twin.plan(desired, written, state)
    assert (second["operations"], second["blockers"]) == ([], [])
    assert converged_after_create(first, second)


def test_three_managed_rooms_converge_and_a_second_plan_is_empty(twin: StateTwin):
    uids = {name: f"UID{index}ROOM" for index, name in enumerate(ROOMS)}
    observed, written = twin.pull(_board(uids)), twin.pull(_board(uids, x_nm=5_000_000))
    # BUILD5B2: existing rooms set managed with a new boundary are updates; the readback is observe (no marker).
    desired = twin.desired(observed, _manage("room", written))
    state = project_state.empty_state()
    first = twin.plan(desired, observed, state)
    rooms = sorted(_mint("pcb/room/", name) for name in ROOMS)
    assert sorted(op["address"] for op in first["operations"]) == rooms
    assert {op["action"] for op in first["operations"]} == {"update"} and _no_adopt_blocker(first)
    assert all(row["ownership"] == "observe" for row in twin.index(written).values() if row["resource_type"] == "room")
    state = twin.after_apply(state, first, written)
    assert [row["native_id"] for row in state["resources"]] == [twin.index(written)[a]["altium"]["properties"]["native_unique_id"] for a in rooms]
    second = twin.plan(desired, written, state)
    assert (second["operations"], second["blockers"]) == ([], [])
    # Without the state file the same readback is three ADOPT_NOT_STORABLE adopts (the BUILD5B2 rollback).
    legacy = build_pcb_plan(desired, written, MIGRATION)
    assert not _no_adopt_blocker(legacy)
    # Three created rooms (absent before) converge the same way.
    empty = twin.pull(_board())
    created_desired = twin.desired(written, _manage("room"))
    create = twin.plan(created_desired, empty, project_state.empty_state())
    assert {op["action"] for op in create["operations"]} == {"create"} and len(create["operations"]) == 3
    state = twin.after_apply(project_state.empty_state(), create, written)
    again = twin.plan(created_desired, written, state)
    assert (again["operations"], again["blockers"]) == ([], [])


def test_adopting_an_existing_room_writes_a_state_row_and_no_native_change(twin: StateTwin):
    observed = twin.pull(_board({"ROOM_A": "UIDAROOM"}))
    desired = twin.desired(observed, _manage("room"))
    state = project_state.empty_state()
    plan = twin.plan(desired, observed, state)
    address = _mint("pcb/room/", "ROOM_A")
    assert [(op["address"], op["action"]) for op in plan["operations"]] == [(address, "adopt")]
    assert plan["operations"][0]["changes"] == [{"path": "/ownership", "before": "observe", "after": "managed"}]
    assert _no_adopt_blocker(plan)
    state = twin.after_apply(state, plan, observed)
    assert [(row["address"], row["native_id"], row["name"]) for row in state["resources"]] == [(address, "UIDAROOM", "ROOM_A")]
    second = twin.plan(desired, observed, state)
    assert (second["operations"], second["blockers"]) == ([], [])
    # A different native object under the same address does not inherit the state row.
    replaced = twin.pull(_board({"ROOM_A": "UIDOTHER"}))
    assert [op["action"] for op in twin.plan(desired, replaced, state)["operations"]] == ["adopt"]


def test_marker_owned_room_without_state_is_imported_in_memory_and_needs_an_import(twin: StateTwin):
    address = _mint("pcb/room/", "ROOM_A")
    observed = twin.pull(_board({"ROOM_A": "etch:" + address}))
    assert twin.index(observed)[address]["ownership"] == "managed"
    desired = twin.desired(observed, _manage("room"))
    state = project_state.empty_state()
    plan = twin.plan(desired, observed, state)
    assert plan["state"]["imported_in_memory"] == [address] and plan["state"]["import_required"] is True
    assert (plan["operations"], plan["blockers"]) == ([], [])
    imported = twin.plan(desired, observed, state, import_state=True)
    assert imported["state"]["import_required"] is False and imported["content_hash"] != plan["content_hash"]
    state = twin.after_apply(state, imported, observed)
    assert [row["address"] for row in state["resources"]] == [address]
    final = twin.plan(desired, observed, state)
    assert final["state"]["imported_in_memory"] == [] and final["state"]["import_required"] is False


def test_b12_first_write_without_a_state_file_plans_applies_and_converges(twin: StateTwin):
    """B12 (LIVE-B25): no .etch/state.json yet. The missing file is the empty state; plan, the state write after
    apply and the second plan must work (C# once refused its own empty state: PROJECT_STATE_INVALID)."""
    uids = {name: f"UID{index}ROOM" for index, name in enumerate(ROOMS)}
    observed, written = twin.pull(_board(uids)), twin.pull(_board(uids, x_nm=5_000_000))
    desired = twin.desired(observed, _manage("room", written))
    first = twin.plan(desired, observed, None)
    assert first["state"]["serial"] == 0 and _no_adopt_blocker(first)
    assert {op["action"] for op in first["operations"]} == {"update"} and len(first["operations"]) == 3
    state = twin.after_apply(None, first, written)
    assert state["serial"] == 1 and len(state["resources"]) == 3
    second = twin.plan(desired, written, state)
    assert (second["operations"], second["blockers"]) == ([], [])


@pytest.mark.parametrize("serial", [True, 1.5, -1, "0"])
@pytest.mark.parametrize("use_cli", [False, True], ids=["python", "csharp"])
def test_b12_serial_must_be_a_non_negative_json_integer(serial, use_cli: bool, tmp_path: Path):
    state = project_state.empty_state() | {"serial": serial}
    if not use_cli:
        with pytest.raises(ValueError, match="PROJECT_STATE_INVALID"):
            project_state.validate(state)
        return
    path = tmp_path / "state.json"
    path.write_text(json.dumps(state))
    missing = tmp_path / "absent"
    # The state is loaded (and refused) before the plan and the bundle are read.
    result = subprocess.run(["dotnet", str(LAZY_CLI), "project-state-after-apply", "--state", path, "--plan", missing,
                             "--observed-manifest", missing, "--observed-objects", missing, "--output", tmp_path / "out.json"],
                            capture_output=True, text=True)
    assert result.returncode != 0 and "PROJECT_STATE_INVALID" in result.stderr


# POUR-WRITE1C (H210 P2): pour ownership lives in the state file (no "etch:" marker, the row is the fingerprint).
def _polygon(address: str, ownership: str = "observe", name: str = "GND_BOTTOM") -> dict:
    return {"address": address, "resource_type": "polygon", "ownership": ownership,
            "spec": {"name": name, "layer_name": "Bottom Layer"}, "altium": {"properties": {}}}


def test_pour_write1c_polygon_is_state_backed_and_apply_records_its_row():
    assert "polygon" in project_state.STATE_BACKED
    poly = _polygon("pcb/polygon/gnd")
    plan = {"operations": [{"address": poly["address"], "action": "create"}]}
    state = project_state.after_apply(project_state.empty_state(), plan, {poly["address"]: poly})
    project_state.validate(state)
    (row,) = state["resources"]
    assert (row["address"], row["resource_type"], row["name"], row["native_id"]) == (poly["address"], "polygon", "GND_BOTTOM", None)
    assert row["last_applied_hash"].startswith("sha256:") and state["serial"] == 1
    assert "etch:" not in json.dumps(state)
    # rerun: nothing applied, the state does not move
    assert project_state.after_apply(state, {"operations": []}, {poly["address"]: poly}) == state


def test_pour_write1c_owned_vs_unowned_polygons_and_import_of_marker_pours():
    owned, hand, legacy = _polygon("pcb/polygon/gnd"), _polygon("pcb/polygon/hand", name="HAND"), _polygon("pcb/polygon/old", "managed", "OLD")
    state = project_state.after_apply(project_state.empty_state(), {"operations": [{"address": owned["address"]}]}, {owned["address"]: owned})
    index, imported = project_state.overlay({p["address"]: p for p in (owned, hand, legacy)}, state)
    assert index[owned["address"]]["ownership"] == "managed" and index[hand["address"]]["ownership"] == "observe"
    assert imported == [legacy["address"]]
    migrated = project_state.imported(state, index, imported)
    assert [r["address"] for r in migrated["resources"]] == sorted([owned["address"], legacy["address"]])
    assert project_state.owned(migrated, "polygon") == {owned["address"], legacy["address"]}


def test_pour_write1c_a_deleted_owned_pour_drops_its_state_row():
    owned = _polygon("pcb/polygon/gnd")
    state = project_state.after_apply(project_state.empty_state(), {"operations": [{"address": owned["address"]}]}, {owned["address"]: owned})
    after = project_state.after_apply(state, {"operations": [{"address": owned["address"], "action": "delete"}]}, {})
    assert after["resources"] == [] and after["serial"] == state["serial"] + 1
    project_state.validate(after)


# POUR-WRITE1E (Flag 3 ruling, H165/H166): after_apply binds a created or adopted pour to its state row by fingerprint
# (net + layer + outline, plus pour order), never by a pulled name or a re-derived address.
def _pour(address: str, name: str, boundary: list, net: str = "pcb/net/gnd", layer_id: int = 32) -> dict:
    return {"address": address, "resource_type": "polygon", "ownership": "observe",
            "spec": {"name": name, "layer_id": layer_id, "layer_name": "Bottom Layer", "net_address": net, "boundary": boundary},
            "altium": {"properties": {}}}


def _manager(order: list[str]) -> dict:
    return {"address": "pcb/polygon-manager/main", "resource_type": "polygon-manager", "ownership": "managed",
            "spec": {"order": order, "shelved_polygon_addresses": []}, "altium": {"properties": {}}}


_BOX_A = [{"x": 0, "y": 0}, {"x": 10, "y": 0}, {"x": 10, "y": 10}]
_BOX_B = [{"x": 20, "y": 0}, {"x": 30, "y": 0}, {"x": 30, "y": 10}]


def _index(*resources: dict) -> dict:
    return {r["address"]: r for r in resources}


def test_pour_write1e_a_renamed_readback_still_binds_the_same_row_by_fingerprint():
    declared = _pour("pcb/polygon/decl", "GND_POUR", _BOX_A)
    renamed = _pour("pcb/polygon/minted", "Polygon 7", _BOX_A)  # readback under another name and address
    plan = {"operations": [{"address": declared["address"], "action": "create"}]}
    state = project_state.after_apply(project_state.empty_state(), plan, _index(renamed, _manager([renamed["address"]])),
                                      desired=_index(declared, _manager([declared["address"]])))
    (row,) = state["resources"]
    assert (row["address"], row["name"]) == (declared["address"], "Polygon 7")
    assert row["fingerprint"] == project_state.polygon_fingerprint(renamed) == project_state.polygon_fingerprint(declared)
    project_state.validate(state)


def test_pour_write1e_two_pours_on_one_net_and_layer_keep_distinct_rows():
    d1, d2 = _pour("pcb/polygon/d1", "GND_A", _BOX_A), _pour("pcb/polygon/d2", "GND_B", _BOX_B)
    # the readback swaps the names: a name bind would cross the rows, the fingerprint does not
    r1, r2 = _pour("pcb/polygon/r1", "GND_B", _BOX_A), _pour("pcb/polygon/r2", "GND_A", _BOX_B)
    plan = {"operations": [{"address": a, "action": "create"} for a in (d1["address"], d2["address"])]}
    state = project_state.after_apply(project_state.empty_state(), plan, _index(r1, r2), desired=_index(d1, d2))
    rows = {row["address"]: row for row in state["resources"]}
    assert rows[d1["address"]]["fingerprint"] == project_state.polygon_fingerprint(d1)
    assert rows[d2["address"]]["fingerprint"] == project_state.polygon_fingerprint(d2)
    assert rows[d1["address"]]["fingerprint"] != rows[d2["address"]]["fingerprint"]


def test_pour_write1e_equal_fingerprints_bind_by_pour_order_and_an_address_alone_never_binds():
    d1, d2 = _pour("pcb/polygon/d1", "A", _BOX_A), _pour("pcb/polygon/d2", "B", _BOX_A)
    r1, r2 = _pour("pcb/polygon/r1", "X", _BOX_A), _pour("pcb/polygon/r2", "Y", _BOX_A)
    plan = {"operations": [{"address": a, "action": "create"} for a in (d2["address"], d1["address"])]}
    state = project_state.after_apply(project_state.empty_state(), plan, _index(r2, r1, _manager([r2["address"], r1["address"]])),
                                      desired=_index(d1, d2, _manager([d1["address"], d2["address"]])))
    assert {row["address"]: row["name"] for row in state["resources"]} == {d1["address"]: "Y", d2["address"]: "X"}
    # a readback at the declared address with another outline is not the pour: no row
    moved = _pour(d1["address"], "A", _BOX_B)
    none = project_state.after_apply(project_state.empty_state(), {"operations": [{"address": d1["address"], "action": "create"}]},
                                     _index(moved), desired=_index(d1))
    assert none["resources"] == []


# POUR-WRITE1F (1E Flag 3): the C# twin (ProviderDataCli project-state-after-apply --desired-*) writes the same
# polygon rows (address, name, fingerprint, hash) as the Python twin for every fingerprint-bind case above.
def _pour_bundle(tmp: Path, tag: str, index: dict) -> Path:
    out = tmp / tag
    source = project(_board())["bundle_input"]
    source["collections"] = {"polygons": [{"schema": "org.etch.pcb-resource", "version": MIRROR_VERSION, **row} for row in index.values()]}
    build_bundle(source, out)
    return out


# POURCONV1 (job 156cfbfb): a declared off-grid outline (8000000 nm is not a whole 2.54 nm coordinate) reads back
# snapped (7999999 nm); the plan calls the two equal (SameNativeLength), so the fingerprint must too, or the created
# pour gets no state row and the convergence re-plan blocks on /ownership observe -> managed.
def _nm_box(x: int) -> list:
    def seg(vx: int, vy: int) -> dict:
        return {"kind": "line", "vertex_nm": [vx, vy], "center_nm": None, "radius_nm": None,
                "start_angle_udeg": None, "end_angle_udeg": None}
    return [seg(x, 20_000_000), seg(16_000_000, 20_000_000), seg(16_000_000, 28_000_000), seg(x, 28_000_000)]


def test_pourconv1_a_created_off_grid_pour_binds_its_snapped_readback_and_reads_managed():
    address = "pcb/polygon/cef143756f96f280da51"
    declared, readback = _pour(address, "AUTHP", _nm_box(8_000_000)), _pour(address, "AUTHP", _nm_box(7_999_999))
    assert project_state.polygon_fingerprint(declared) == project_state.polygon_fingerprint(readback)
    assert project_state.polygon_fingerprint(declared) != project_state.polygon_fingerprint(_pour(address, "AUTHP", _nm_box(7_999_997)))
    plan = {"operations": [{"address": address, "action": "create"}]}
    state = project_state.after_apply(project_state.empty_state(), plan, _index(readback, _manager([address])),
                                      desired=_index(declared, _manager([address])))
    assert [row["address"] for row in state["resources"]] == [address]
    overlaid, imported = project_state.overlay(_index(readback, _manager([address])), state)
    assert (overlaid[address]["ownership"], imported) == ("managed", [])


_D1, _D2 = _pour("pcb/polygon/d1", "A", _BOX_A), _pour("pcb/polygon/d2", "B", _BOX_A)
_PARITY_CASES = {
    "renamed": ([_pour("pcb/polygon/decl", "GND_POUR", _BOX_A), _manager(["pcb/polygon/decl"])],
                [_pour("pcb/polygon/minted", "Polygon 7", _BOX_A), _manager(["pcb/polygon/minted"])], ["pcb/polygon/decl"]),
    "distinct": ([_pour("pcb/polygon/d1", "GND_A", _BOX_A), _pour("pcb/polygon/d2", "GND_B", _BOX_B)],
                 [_pour("pcb/polygon/r1", "GND_B", _BOX_A), _pour("pcb/polygon/r2", "GND_A", _BOX_B)],
                 ["pcb/polygon/d1", "pcb/polygon/d2"]),
    "order": ([_D1, _D2, _manager([_D1["address"], _D2["address"]])],
              [_pour("pcb/polygon/r2", "Y", _BOX_A), _pour("pcb/polygon/r1", "X", _BOX_A),
               _manager(["pcb/polygon/r2", "pcb/polygon/r1"])], ["pcb/polygon/d2", "pcb/polygon/d1"]),
    "no-bind": ([_D1], [_pour(_D1["address"], "A", _BOX_B)], [_D1["address"]]),
    "off-grid": ([_pour("pcb/polygon/cef143756f96f280da51", "AUTHP", _nm_box(8_000_000)), _manager(["pcb/polygon/cef143756f96f280da51"])],
                 [_pour("pcb/polygon/cef143756f96f280da51", "AUTHP", _nm_box(7_999_999)), _manager(["pcb/polygon/cef143756f96f280da51"])],
                 ["pcb/polygon/cef143756f96f280da51"]),
    # POURCONV3 LOW-4: negative values and the -63 -> -64 half tie round away from zero on both sides.
    "off-grid-negative": ([_pour("pcb/polygon/n1", "N1", _nm_box(-8_000_000)), _pour("pcb/polygon/n2", "N2", _nm_box(-63), layer_id=1),
                           _manager(["pcb/polygon/n1", "pcb/polygon/n2"])],
                          [_pour("pcb/polygon/n1", "N1", _nm_box(-7_999_999)), _pour("pcb/polygon/n2", "N2", _nm_box(-63), layer_id=1),
                           _manager(["pcb/polygon/n1", "pcb/polygon/n2"])], ["pcb/polygon/n1", "pcb/polygon/n2"]),
}


@pytest.mark.parametrize("case", sorted(_PARITY_CASES))
def test_pour_write1f_csharp_twin_writes_the_same_fingerprint_rows_as_python(case: str, tmp_path: Path):
    desired_rows, after_rows, created = _PARITY_CASES[case]
    desired, after = _pour_bundle(tmp_path, "desired", _index(*desired_rows)), _pour_bundle(tmp_path, "after", _index(*after_rows))
    plan = {"operations": [{"address": a, "action": "create"} for a in created]}
    python = project_state.after_apply(project_state.empty_state(), plan, StateTwin.index(after), desired=StateTwin.index(desired))
    state_path, plan_path, out = tmp_path / "state.json", tmp_path / "plan.json", tmp_path / "state-after.json"
    state_path.write_text(project_state.canonical(project_state.empty_state()))
    plan_path.write_text(json.dumps(plan))
    StateTwin(tmp_path, True)._cli("project-state-after-apply", "--state", state_path, "--plan", plan_path,
                                   "--observed-manifest", after / "manifest.json", "--observed-objects", after,
                                   "--desired-manifest", desired / "manifest.json", "--desired-objects", desired, "--output", out)
    csharp = project_state.validate(json.loads(out.read_text()))
    assert csharp["resources"] == python["resources"]
    # AUTH2D: the C# writer stores content_hash like Python, so the files are byte-identical.
    assert out.read_text(encoding="utf-8") == project_state.canonical(python)
    assert (case == "no-bind") == (python["resources"] == [])


# POURCONV2: a state row keyed before POURCONV1 hashed the raw read-back outline. A read-back value that is not on
# the Decimal grid (63 nm snaps to 64 nm, e.g. a double-rounded half coordinate) gives a different grid fingerprint;
# the row must still bind (legacy fingerprint) and be re-keyed in place by the next apply, never orphaned.
@pytest.mark.parametrize("csharp", [False, True], ids=["python", "csharp"])
def test_pourconv2_a_legacy_raw_fingerprint_row_still_binds_and_is_rekeyed(csharp: bool, tmp_path: Path):
    observed_address, row_address = "pcb/polygon/0b5e1f0e2a7d9c4433aa", "pcb/polygon/legacy-row-address"
    pour = _pour(observed_address, "AUTHP", _nm_box(63))
    spec = pour["spec"]
    legacy = design_merkle.qualified_hash({"net_address": spec.get("net_address"), "layer_id": spec.get("layer_id"),
                                           "boundary": spec.get("boundary")})
    assert legacy != project_state.polygon_fingerprint(pour)  # the grid fingerprint alone would orphan the row
    state = project_state.empty_state()
    state["resources"] = [{"address": row_address, "resource_type": "polygon", "ownership": "managed", "native_id": None,
                           "name": "AUTHP", "last_applied_hash": "sha256:" + "0" * 64, "fingerprint": legacy}]
    state = project_state.validate(state)
    assert project_state.bind_polygons(_index(pour, _manager([observed_address])), {r["address"]: r for r in state["resources"]}) \
        == {observed_address: row_address}
    plan = {"operations": [{"address": observed_address, "action": "update"}]}
    index = _index(pour, _manager([observed_address]))
    if csharp:
        bundle = _pour_bundle(tmp_path, "after", index)
        state_path, plan_path, out = tmp_path / "state.json", tmp_path / "plan.json", tmp_path / "state-after.json"
        state_path.write_text(project_state.canonical(state))
        plan_path.write_text(json.dumps(plan))
        StateTwin(tmp_path, True)._cli("project-state-after-apply", "--state", state_path, "--plan", plan_path,
                                       "--observed-manifest", bundle / "manifest.json", "--observed-objects", bundle,
                                       "--desired-manifest", bundle / "manifest.json", "--desired-objects", bundle,
                                       "--before-manifest", bundle / "manifest.json", "--before-objects", bundle, "--output", out)
        after = project_state.validate(json.loads(out.read_text()))
    else:
        after = project_state.after_apply(state, plan, index, desired=index, before=index)
    assert [(r["address"], r["fingerprint"]) for r in after["resources"]] == [(row_address, project_state.polygon_fingerprint(pour))]


def _legacy_fingerprint(pour: dict) -> str:
    spec = pour["spec"]
    return design_merkle.qualified_hash({"net_address": spec.get("net_address"), "layer_id": spec.get("layer_id"),
                                         "boundary": spec.get("boundary")})


def _polygon_row(address: str, fingerprint: str, name: str = "P") -> dict:
    return {"address": address, "resource_type": "polygon", "ownership": "managed", "native_id": None, "name": name,
            "last_applied_hash": "sha256:" + "0" * 64, "fingerprint": fingerprint}


def _after_apply_twin(csharp: bool, tmp_path: Path, state: dict, plan: dict, index: dict) -> tuple[dict, int]:
    if not csharp:
        return project_state.after_apply_counted(state, plan, index, desired=index, before=index)
    bundle = _pour_bundle(tmp_path, "after", index)
    state_path, plan_path, out = tmp_path / "state.json", tmp_path / "plan.json", tmp_path / "state-after.json"
    state_path.write_text(project_state.canonical(state))
    plan_path.write_text(json.dumps(plan))
    stdout = StateTwin(tmp_path, True)._cli("project-state-after-apply", "--state", state_path, "--plan", plan_path,
                                            "--observed-manifest", bundle / "manifest.json", "--observed-objects", bundle,
                                            "--desired-manifest", bundle / "manifest.json", "--desired-objects", bundle,
                                            "--before-manifest", bundle / "manifest.json", "--before-objects", bundle, "--output", out)
    return project_state.validate(json.loads(out.read_text())), json.loads(stdout.strip().splitlines()[-1])["rekeyed_rows"]


# POURCONV3 MEDIUM-1: a legacy-keyed row of a pour the apply never touches is re-keyed whenever the state is written.
@pytest.mark.parametrize("csharp", [False, True], ids=["python", "csharp"])
def test_pourconv3_an_untouched_legacy_row_is_rekeyed_when_the_state_is_written(csharp: bool, tmp_path: Path):
    held, touched = _pour("pcb/polygon/held", "HELD", _nm_box(63)), _pour("pcb/polygon/touched", "T", _BOX_B, layer_id=1)
    index = _index(held, touched, _manager([held["address"], touched["address"]]))
    state = project_state.validate({**project_state.empty_state(), "resources": [
        _polygon_row("pcb/polygon/held-row", _legacy_fingerprint(held), "HELD"),
        _polygon_row(touched["address"], project_state.polygon_fingerprint(touched), "T")]})
    after, rekeyed = _after_apply_twin(csharp, tmp_path, state, {"operations": [{"address": touched["address"], "action": "update"}]}, index)
    assert [(r["address"], r["fingerprint"]) for r in after["resources"]] == [
        ("pcb/polygon/held-row", project_state.polygon_fingerprint(held)), (touched["address"], project_state.polygon_fingerprint(touched))]
    assert rekeyed == 1
    unchanged, none = _after_apply_twin(csharp, tmp_path, after, {"operations": [{"address": touched["address"], "action": "update"}]}, index)
    assert (unchanged["resources"], none) == (after["resources"], 0)


# POURCONV3 LOW-3: a legacy-keyed row keeps its own pour; a grid-keyed row never takes it first. 63 nm and 64 nm
# outlines share the grid fingerprint (63 snaps to 64); the old grid-first pass gave the 63 pour the 64 pour's row
# and orphaned the legacy row. Identical pours pair deterministically: the legacy row wins the first pour.
@pytest.mark.parametrize("csharp", [False, True], ids=["python", "csharp"])
def test_pourconv3_legacy_rows_keep_their_own_pour_before_grid_rows(csharp: bool, tmp_path: Path):
    p63, p64 = _pour("pcb/polygon/p63", "A", _nm_box(63)), _pour("pcb/polygon/p64", "B", _nm_box(64))
    assert project_state.polygon_fingerprint(p63) == project_state.polygon_fingerprint(p64) != _legacy_fingerprint(p63)
    index = _index(p63, p64, _manager([p63["address"], p64["address"]]))
    rows = [_polygon_row("pcb/polygon/a-grid", project_state.polygon_fingerprint(p64), "B"),
            _polygon_row("pcb/polygon/z-legacy", _legacy_fingerprint(p63), "A")]
    assert project_state.bind_polygons(index, {r["address"]: r for r in rows}) == \
        {p63["address"]: "pcb/polygon/z-legacy", p64["address"]: "pcb/polygon/a-grid"}
    state = project_state.validate({**project_state.empty_state(), "resources": rows})
    after, rekeyed = _after_apply_twin(csharp, tmp_path, state, {"operations": [{"address": p64["address"], "action": "update"}]}, index)
    assert [r["address"] for r in after["resources"]] == ["pcb/polygon/a-grid", "pcb/polygon/z-legacy"]
    assert rekeyed == 1
    twin = _pour("pcb/polygon/p63b", "A", _nm_box(63))
    both = _index(p63, twin, _manager([p63["address"], twin["address"]]))
    assert project_state.bind_polygons(both, {r["address"]: r for r in rows}) == \
        {p63["address"]: "pcb/polygon/z-legacy", twin["address"]: "pcb/polygon/a-grid"}


# POURCONV3 LOW-2: a *_nm value beyond LengthCore.MaxNm (1e12) stays as it is, like C# (IR v2 refuses integers
# outside int64, so the Decimal overflow near 1e28 cannot reach the fingerprint; the guard mirrors C# anyway).
@pytest.mark.parametrize("nm", [2 * 10**12, -(2**63 - 1)])
def test_pourconv3_a_huge_nm_value_is_left_unchanged_like_csharp(nm: int):
    assert project_state._snap_native_lengths({"x_nm": nm}, False) == {"x_nm": nm}
    assert project_state._snap_native_lengths(_nm_box(nm), True)[0]["vertex_nm"][0] == nm
    assert project_state.polygon_fingerprint(_pour("pcb/polygon/huge", "H", _nm_box(nm))).startswith("sha256:")
