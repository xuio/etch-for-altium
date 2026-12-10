"""B11: a component's position lock and its primitive lock are two fields.

Altium turns "Lock Primitives" (IPCB_Group.PrimitiveLock) on for every footprint an ECO places; it keeps the pads
inside the component and never means "do not move the part". The position lock is the component's Locked property
(IPCB_Primitive.Moveable == false). `locked` is the position lock, `primitive_lock` the primitive lock; the placement
planner reads only `locked`. Both twins (Python pcb_mirror/design_plan and the C# ProviderData CLI) run every case.
"""
from __future__ import annotations

import json
import re
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash, read_collections
from etch_for_altium.design_plan import build_pcb_plan
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI
from test_placement_plan import board, part, plan as placement_plan

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = ROOT / "native/managed-plugin/src/Etch.Plugin"
MIGRATION = qualified_hash({"registry": "component-lock-fields"})


def _component(*, locked: bool, primitive_lock: bool | None) -> dict:
    row = {"correlation_key": "source-uid:SU1", "designator": "U1", "comment": "c", "source_designator": "U1",
           "source_unique_id": "SU1", "source_hierarchical_path": "", "source_library": None, "source_reference": None,
           "library_address": "observe:unknown", "side": "top", "at_nm": [1_000_000, 2_000_000], "rotation_udeg": 0,
           "locked": locked, "unique_id": "N1"}
    if primitive_lock is not None:
        row["primitive_lock"] = primitive_lock
    return row


def _snapshot(components: list[dict]) -> dict:
    rows = {"components": components}
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"rows": rows}), "provider_fingerprint": qualified_hash({"provider": 1}), **rows}


@pytest.fixture(params=["python", "csharp"])
def engine(request) -> str:
    return request.param


def _pull(engine: str, tmp_path: Path, name: str, components: list[dict]) -> Path:
    out = tmp_path / name
    if engine == "python":
        source = project(_snapshot(components))["bundle_input"]
        build_bundle(source, out)
    else:
        snapshot = tmp_path / f"{name}.snapshot.json"
        snapshot.write_text(json.dumps(_snapshot(components)))
        result = subprocess.run(["dotnet", str(LAZY_CLI), "project-pcb-snapshot", "--snapshot", str(snapshot), "--output", str(out)],
                                capture_output=True, text=True)
        assert result.returncode == 0, result.stderr
    return out


def _spec(root: Path) -> dict:
    return read_collections(root / "manifest.json", root)["components"][0]["spec"]


def _desired(observed: Path, tmp_path: Path, name: str, edit) -> Path:
    """A desired bundle = the pulled one, its component managed and its spec edited (same native binding and policy)."""
    manifest = json.loads((observed / "manifest.json").read_text())
    collections = deepcopy(read_collections(observed / "manifest.json", observed))
    collections["components"][0]["ownership"] = "managed"  # observe resources are never diffed
    edit(collections["components"][0]["spec"])
    source = project(_snapshot([]))["bundle_input"]
    source["native"], source["policy_hash"], source["collections"] = manifest["native"], manifest["policy_hash"], collections
    out = tmp_path / name
    build_bundle(source, out)
    return out


def _plan(engine: str, tmp_path: Path, desired: Path, observed: Path) -> dict:
    if engine == "python":
        return build_pcb_plan(desired, observed, MIGRATION)
    out = tmp_path / f"plan-{desired.name}.json"
    result = subprocess.run(["dotnet", str(LAZY_CLI), "plan-design-pcb", "--desired-manifest", str(desired / "manifest.json"),
                             "--desired-objects", str(desired), "--observed-manifest", str(observed / "manifest.json"),
                             "--observed-objects", str(observed), "--migration-fingerprint", MIGRATION, "--output", str(out)],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads(out.read_text())


def _changed_paths(plan: dict) -> list[str]:
    return sorted(change["path"] for row in plan["operations"] for change in row.get("changes") or [])


def test_pull_reads_the_position_lock_from_moveable_and_the_primitive_lock_separately():
    text = (PLUGIN / "PcbMirrorActions.cs").read_text()
    body = text[text.index('["correlation_key"] = ComponentKey(value)'):]
    body = body[:body.index("};")]
    assert re.search(r'\["locked"\] = !\(\(PCB\.IPCB_Primitive\)value\)\.GetState_Moveable\(\)', body), "locked must be the position lock"
    assert '["primitive_lock"] = group.GetState_PrimitiveLock()' in body


def test_apply_writes_the_position_lock_through_moveable_and_keeps_an_omitted_primitive_lock():
    text = (PLUGIN / "DesignPcbStateActions.cs").read_text()
    assert "SetState_Moveable(!locked)" in text
    assert 'spec["primitive_lock"] is JsonValue' in text
    assert 'group.SetState_PrimitiveLock(spec["locked"]' not in text, "locked must never write the primitive lock"


def test_pulled_component_carries_both_fields(engine: str, tmp_path: Path):
    spec = _spec(_pull(engine, tmp_path, "observed", [_component(locked=False, primitive_lock=True)]))
    assert spec["locked"] is False and spec["primitive_lock"] is True


def test_round_trip_of_both_fields_plans_nothing_and_each_field_is_its_own_change(engine: str, tmp_path: Path):
    observed = _pull(engine, tmp_path, "observed", [_component(locked=False, primitive_lock=True)])
    same = _desired(observed, tmp_path, "same", lambda spec: None)
    assert _plan(engine, tmp_path, same, observed)["operations"] == []
    lock = _desired(observed, tmp_path, "lock", lambda spec: spec.update(locked=True))
    assert _changed_paths(_plan(engine, tmp_path, lock, observed)) == ["/spec/locked"]
    unlock = _desired(observed, tmp_path, "unprim", lambda spec: spec.update(primitive_lock=False))
    assert _changed_paths(_plan(engine, tmp_path, unlock, observed)) == ["/spec/primitive_lock"]


def test_an_ir_without_primitive_lock_keeps_the_board_value(engine: str, tmp_path: Path):
    observed = _pull(engine, tmp_path, "observed", [_component(locked=False, primitive_lock=True)])
    legacy = _desired(observed, tmp_path, "legacy", lambda spec: spec.pop("primitive_lock"))
    assert _plan(engine, tmp_path, legacy, observed)["operations"] == []


def test_planner_moves_a_part_whose_primitives_are_locked(tmp_path: Path):
    parts = [part("U1", (15, 9), [("1", "A", 0, 0)], size=(2, 2), locked=False),
             part("R1", (17, 9), [("1", "A", 0, 0)], size=(2, 1), locked=False)]
    for row in parts:
        row["primitive_lock"] = True
    data = board(parts)
    result = placement_plan(data, tmp_path)
    assert result["status"] == "planned" and result["locked_not_moved"] == []


def _guard_source(name: str) -> str:
    return (PLUGIN / name).read_text()


def test_rotation_guard_reads_the_position_lock():
    text = _guard_source("PcbComponentRotationActions.cs")
    guard = text[:text.index('ApiException(409, "ROT_COMPONENT_LOCKED"')]
    guard = guard[guard.rindex("var locked ="):]
    assert "PcbComponentLock.PositionLocked(" in guard and "GetState_PrimitiveLock" not in guard


def test_groups_guards_read_the_position_lock_and_restore_both_locks():
    text = _guard_source("PcbGroupActions.cs")
    assert "GetState_PrimitiveLock" not in text and "SetState_PrimitiveLock" not in text
    assert text.count("PcbComponentLock.PositionLocked(") >= 2
    assert text.count("PcbComponentLock.MoveUnlocked(") >= 2


def test_room_target_guard_reads_the_position_lock_and_keeps_the_primitive_lock():
    text = _guard_source("RoomActions.cs")
    body = text[text.index('"TARGET_COMPONENT_LOCKED"') - 200:]
    body = body[:body.index("return component;")]
    assert "PcbComponentLock.PositionLocked(component)" in body
    assert "GetState_PrimitiveLock" not in body and "SetState_PrimitiveLock" not in body
    assert 'SetState_Moveable(!JsonFields.Bool(properties, "locked", false))' in body
