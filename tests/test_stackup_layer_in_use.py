"""STACK-APPLY3 (H215): removing a copper layer that native objects still use is a plan-time blocker (LAYER_IN_USE,
naming the objects), so plan and apply agree; an internal plane whose only object is Altium's derived split plane is
free and plans as a writable removal. The snapshot carries each removable layer's users; both planner twins (Python
design_plan and the C# DesignPlanCore through ProviderDataCli) give the same blockers."""
from __future__ import annotations

import json
import subprocess
from copy import deepcopy
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import build_bundle, qualified_hash
from etch_for_altium.design_plan import approval_request, build_pcb_plan, layer_in_use_reason
from etch_for_altium.pcb_mirror import SNAPSHOT_SCHEMA, VERSION, project
from providerdata_cli import LAZY_CLI

ROOT = Path(__file__).resolve().parents[1]
MIGRATION = qualified_hash({"registry": "stack-remove"})
STACK = "pcb/layer-stack/physical"


def _layer(index: int, layer_id: int, name: str, role: str, users: list[str] | None = None, removal: dict | None = None) -> dict:
    row = {"index": index, "layer_id": layer_id, "name": name, "role": role, "copper_thickness_nm": 35_001,
           "dielectric": {"material": "FR-4", "height_nm": 200_000, "dielectric_constant_ppm": 4_400_000,
                          "loss_tangent_ppb": 0, "type": 0, "is_stiffener": False} if layer_id != 32 else None,
           "plane_net_name": "" if role == "internal-plane" else None}
    if users is not None:
        row["users"] = users
    if removal is not None:
        row["removal"] = removal
    return row


def _snapshot(users: list[str] | None, removal: dict | None = None, middle: tuple[int, str, str] = (39, "GND", "internal-plane")) -> dict:
    layers = [_layer(0, 1, "Top Layer", "signal"), _layer(1, *middle, users, removal), _layer(2, 32, "Bottom Layer", "signal")]
    return {"schema": SNAPSHOT_SCHEMA, "version": VERSION, "path": "C:/lab/board.PcbDoc", "document_id": "lab-board",
            "native_sha256": qualified_hash({"layers": layers}), "provider_fingerprint": qualified_hash({"provider": 1}),
            "layers": layers}


def _plan(tmp_path: Path, users: list[str] | None, removal: dict | None = None,
          middle: tuple[int, str, str] = (39, "GND", "internal-plane")) -> tuple[dict, dict, Path]:
    source = project(_snapshot(users, removal, middle))["bundle_input"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    stack = next(row for rows in desired["collections"].values() for row in rows if row.get("address") == STACK)
    stack["ownership"] = "managed"
    stack["spec"]["layers"] = [row for row in stack["spec"]["layers"] if row["layer_id"] != middle[0]]
    for index, row in enumerate(stack["spec"]["layers"]):
        row["index"] = index
    build_bundle(desired, tmp_path / "desired")
    request = approval_request(build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION))
    plan = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION, request["approvals"])
    return source, plan, tmp_path


def _csharp(tmp_path: Path) -> dict | None:
    result = subprocess.run(["dotnet", str(LAZY_CLI), "plan-design-pcb",
                             "--desired-manifest", str(tmp_path / "desired/manifest.json"), "--desired-objects", str(tmp_path / "desired"),
                             "--observed-manifest", str(tmp_path / "observed/manifest.json"), "--observed-objects", str(tmp_path / "observed"),
                             "--migration-fingerprint", MIGRATION, "--output", str(tmp_path / "cs-plan.json")],
                            capture_output=True, text=True)
    assert result.returncode == 0, result.stderr
    return json.loads((tmp_path / "cs-plan.json").read_text())


def _stack_blockers(plan: dict) -> list[dict]:
    return [row for row in plan["blockers"] if row["address"] == STACK]


@pytest.mark.parametrize("users", [None, []], ids=["no-census", "empty-census"])
def test_an_unused_signal_layer_plans_as_a_writable_removal(tmp_path: Path, users):
    source, plan, _ = _plan(tmp_path, users, None, (2, "Mid-Layer 1", "signal"))
    stack = next(row for rows in source["collections"].values() for row in rows if row.get("address") == STACK)
    assert "layer_users" not in stack["altium"]["properties"]  # no users -> no evidence key, unchanged hashes
    assert [row["address"] for row in plan["operations"]] == [STACK]
    assert _stack_blockers(plan) == []
    assert "blocker_codes" not in plan["summary"]
    csharp = _csharp(tmp_path)
    if csharp is not None:
        # The C# twin runs without approvals, so only its coded blockers matter here: none.
        assert [row for row in _stack_blockers(csharp) if "code" in row] == [] and "blocker_codes" not in csharp["summary"]


PLANE_REFUSAL = ("Removing internal plane layer GND (layer_id 39) is not supported through the API: Altium restores "
                 "the plane on save + reopen; remove the layer in Altium's Layer Stack Manager.")


@pytest.mark.parametrize("users", [None, []], ids=["no-census", "empty-census"])
def test_an_unused_plane_is_refused_at_plan_time(tmp_path: Path, users):
    """STACK-REFUSE1 (ruling main 14:46): plane-layer removal does not survive save + reopen live (apC9, apC10)."""
    _, plan, _ = _plan(tmp_path, users)
    blockers = _stack_blockers(plan)
    assert [row["code"] for row in blockers] == ["LAYER_REMOVE_PLANE_UNSUPPORTED"]
    assert blockers[0]["reason"] == PLANE_REFUSAL
    assert plan["summary"]["blocker_codes"] == ["LAYER_REMOVE_PLANE_UNSUPPORTED"]
    csharp = _csharp(tmp_path)
    if csharp is not None:
        assert _stack_blockers(csharp) == blockers
        assert csharp["summary"]["blocker_codes"] == ["LAYER_REMOVE_PLANE_UNSUPPORTED"]


def test_a_plane_with_objects_is_blocked_at_plan_time_naming_them(tmp_path: Path):
    source, plan, _ = _plan(tmp_path, ["via:v2", "track:t1"])
    stack = next(row for rows in source["collections"].values() for row in rows if row.get("address") == STACK)
    assert stack["altium"]["properties"]["layer_users"] == {"39": ["track:t1", "via:v2"]}
    assert all("users" not in row for row in stack["spec"]["layers"])
    blockers = _stack_blockers(plan)
    assert [row["code"] for row in blockers] == ["LAYER_IN_USE"]
    assert blockers[0]["reason"] == "Layer GND (layer_id 39) is used by 2 native object(s): track:t1, via:v2; delete or move them first."
    assert blockers[0]["reason"] == layer_in_use_reason("GND", 39, ["track:t1", "via:v2"])
    assert plan["summary"]["blocker_codes"] == ["LAYER_IN_USE"]
    csharp = _csharp(tmp_path)
    if csharp is not None:
        assert _stack_blockers(csharp) == blockers
        assert csharp["summary"]["blocker_codes"] == ["LAYER_IN_USE"]


def test_layer_users_are_evidence_not_a_change(tmp_path: Path):
    """The census is readback: a desired stack whose layer_users differ from the board's (objects deleted since the
    pull) plans no change for it."""
    source = project(_snapshot(["track:t1"]))["bundle_input"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    stack = next(row for rows in desired["collections"].values() for row in rows if row.get("address") == STACK)
    stack["ownership"] = "managed"
    stack["altium"]["properties"].pop("layer_users")
    build_bundle(desired, tmp_path / "desired")
    plan = build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)
    assert plan["operations"] == []


def test_plan_and_apply_share_the_in_use_message():
    """The apply-time refusal (StackupTopologyPlan, live board) and both plan-time twins word LAYER_IN_USE the same."""
    template = "is used by {count} native object(s): {objects}; delete or move them first."
    plan_cs = (ROOT / "native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs").read_text()
    apply_cs = (ROOT / "native/managed-plugin/src/Etch.Plugin/StackupTopologyPlan.cs").read_text()
    needle = '$"Layer {name} (layer_id {id}) is used by {users.Length} native object(s): {string.Join(", ", users)}; delete or move them first."'
    assert needle in plan_cs and needle in apply_cs
    assert layer_in_use_reason("X", 2, ["a:1"]) == "Layer X (layer_id 2) " + template.format(count=1, objects="a:1")


GND_REMOVAL = {"split_planes": [{"net": "GND"}], "plane_connections": [{"net": "GND", "vias": 3, "pads": 2}]}


def _stack_operation(plan: dict) -> dict:
    return next(row for row in plan["operations"] if row["address"] == STACK)


def test_plane_removal_lists_its_split_planes_and_warns_about_plane_connections(tmp_path: Path):
    """STACK-APPLY8 (ruling 14:01): removing a plane deletes its own split planes in the same apply; the plan lists
    them (count + nets) and warns LAYER_REMOVE_DROPS_PLANE_CONNECTIONS (nets with via/pad counts). Since STACK-REFUSE1
    the plan is blocked (LAYER_REMOVE_PLANE_UNSUPPORTED); the listing and the warning stay."""
    source, plan, _ = _plan(tmp_path, None, GND_REMOVAL)
    stack = next(row for rows in source["collections"].values() for row in rows if row.get("address") == STACK)
    assert stack["altium"]["properties"]["layer_removal"] == {"39": GND_REMOVAL}
    assert all("removal" not in row for row in stack["spec"]["layers"])
    assert plan["summary"]["blocker_codes"] == ["LAYER_REMOVE_PLANE_UNSUPPORTED"]  # STACK-REFUSE1; warning stays
    assert _stack_operation(plan)["layer_removals"] == [
        {"layer_id": 39, "name": "GND", "split_plane_count": 1, "split_plane_nets": ["GND"]}]
    assert plan["warnings"] == [{
        "code": "LAYER_REMOVE_DROPS_PLANE_CONNECTIONS", "address": STACK, "layer_id": 39, "name": "GND",
        "nets": [{"net": "GND", "vias": 3, "pads": 2}],
        "message": "Removing layer GND (layer_id 39) drops the plane connection of 1 net(s): GND (3 via(s), 2 pad(s))."}]
    assert plan["summary"]["warning_codes"] == ["LAYER_REMOVE_DROPS_PLANE_CONNECTIONS"]
    csharp = _csharp(tmp_path)
    if csharp is not None:
        assert _stack_blockers(csharp) == _stack_blockers(plan)
        assert _stack_operation(csharp)["layer_removals"] == _stack_operation(plan)["layer_removals"]
        assert csharp["warnings"] == plan["warnings"]
        assert csharp["summary"]["warning_codes"] == ["LAYER_REMOVE_DROPS_PLANE_CONNECTIONS"]


def test_a_plane_without_connections_lists_split_planes_without_a_warning(tmp_path: Path):
    removal = {"split_planes": [{"net": "GND"}, {"net": "VCC"}], "plane_connections": []}
    _, plan, _ = _plan(tmp_path, None, removal)
    assert _stack_operation(plan)["layer_removals"] == [
        {"layer_id": 39, "name": "GND", "split_plane_count": 2, "split_plane_nets": ["GND", "VCC"]}]
    assert "warnings" not in plan and "warning_codes" not in plan["summary"]
    csharp = _csharp(tmp_path)
    if csharp is not None:
        assert _stack_operation(csharp)["layer_removals"] == _stack_operation(plan)["layer_removals"]
        assert "warnings" not in csharp


def test_layer_removal_evidence_is_not_a_change(tmp_path: Path):
    source = project(_snapshot(None, GND_REMOVAL))["bundle_input"]
    build_bundle(source, tmp_path / "observed")
    desired = deepcopy(source)
    stack = next(row for rows in desired["collections"].values() for row in rows if row.get("address") == STACK)
    stack["ownership"] = "managed"
    stack["altium"]["properties"].pop("layer_removal")
    build_bundle(desired, tmp_path / "desired")
    assert build_pcb_plan(tmp_path / "desired", tmp_path / "observed", MIGRATION)["operations"] == []


def test_a_pour_on_a_signal_layer_still_blocks_its_removal(tmp_path: Path):
    _, plan, _ = _plan(tmp_path, ["polygon:p1"], None, (2, "Mid-Layer 1", "signal"))
    assert [row["code"] for row in _stack_blockers(plan)] == ["LAYER_IN_USE"]
    assert "warnings" not in plan and "layer_removals" not in _stack_operation(plan)
    csharp = _csharp(tmp_path)
    if csharp is not None:
        assert _stack_blockers(csharp) == _stack_blockers(plan)


def test_plans_with_layer_removals_and_warnings_match_the_plan_schema(tmp_path: Path):
    import jsonschema
    schema = json.loads((ROOT / "schemas/design-plan-2.0.0.schema.json").read_text())
    _, plan, _ = _plan(tmp_path, None, GND_REMOVAL)
    jsonschema.validate(plan, schema)


def test_plan_twins_word_the_plane_connection_warning_the_same():
    from etch_for_altium.design_plan import drops_plane_connections_message
    needle = '$"Removing layer {name} (layer_id {id}) drops the plane connection of {rows.Length} net(s): {string.Join(", ", rows.Select(row => $"{row.Net} ({row.Vias} via(s), {row.Pads} pad(s))"))}."'
    for path in ("native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs", "native/managed-plugin/src/Etch.Plugin/StackupTopologyPlan.cs"):
        assert needle in (ROOT / path).read_text(), path
    assert drops_plane_connections_message("GND", 39, [{"net": "GND", "vias": 3, "pads": 2}]) == \
        "Removing layer GND (layer_id 39) drops the plane connection of 1 net(s): GND (3 via(s), 2 pad(s))."


def test_plane_connection_warning_is_a_declared_warning_code():
    from pathlib import Path
    from etch_for_altium import etch_errors
    assert etch_errors.CODES["LAYER_REMOVE_DROPS_PLANE_CONNECTIONS"][0] is False
    doc = (Path(__file__).resolve().parents[1] / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
    assert "`LAYER_REMOVE_DROPS_PLANE_CONNECTIONS`" in doc


def test_plan_twins_word_the_plane_refusal_the_same():
    from etch_for_altium import etch_errors
    from etch_for_altium.design_plan import plane_removal_unsupported_message
    needle = ('$"Removing internal plane layer {name} (layer_id {id}) is not supported through the API: Altium restores '
              'the plane on save + reopen; remove the layer in Altium\'s Layer Stack Manager."')
    for path in ("native/managed-plugin/src/Etch.ProviderData/DesignPlanCore.cs", "native/managed-plugin/src/Etch.Plugin/StackupTopologyPlan.cs"):
        assert needle in (ROOT / path).read_text(), path
    assert plane_removal_unsupported_message("GND", 39) == PLANE_REFUSAL
    assert etch_errors.CODES["LAYER_REMOVE_PLANE_UNSUPPORTED"][0] is False
    assert "`LAYER_REMOVE_PLANE_UNSUPPORTED`" in (ROOT / "docs" / "ERROR-CODES.md").read_text(encoding="utf-8")
