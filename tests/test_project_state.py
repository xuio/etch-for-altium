"""OWN-1 (owner H165): design.pcb ownership of state-backed kinds (layer stack, room) lives in the project state file.

Both twins (Python project_state/design_plan and the C# ProviderData CLI) run every case.
"""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium import project_state
from etch_for_altium.design_merkle import build_bundle, read_collections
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
