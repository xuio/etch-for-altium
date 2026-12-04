from __future__ import annotations

from copy import deepcopy
import json
from pathlib import Path

import pytest

from etch_for_altium.design_merkle import VERSION, build_bundle, diff_bundles, qualified_hash, read_collections, verify_bundle
from etch_for_altium.placement_grouping import INTENT_SCHEMA, compile_grouping


def _component(designator: str, index: int, rotation: int = 0) -> dict:
    address = f"pcb/component/c-{index:020d}"
    return {
        "schema": "org.etch.pcb-resource", "version": VERSION, "address": address,
        "resource_type": "component", "ownership": "observe",
        "spec": {
            "library_address": "library/component/c-0402", "designator": designator, "comment": "100n",
            "side": "top", "at_nm": [20_000_000 + index * 1_000_000, 20_000_000],
            "rotation_udeg": rotation, "locked": True,
            "source_link": {"correlation_key": f"source-uid:{designator}", "source_unique_id": designator,
                            "source_hierarchical_path": "Fixture", "source_designator": designator,
                            "source_library": "fixture.SchLib", "source_reference": "C-0402"},
            "room_addresses": [], "room_address": None,
        },
        "altium": {"object_kind": "IPCB_Component", "round_trip_required": True,
                   "properties": {"identity": "source correlation; volatile native UniqueID excluded"}},
        "ignore_changes": ["/spec/room_address", "/spec/room_addresses"],
    }


def _observed(root: Path, *, rotation: int = 0, existing_class: bool = False) -> tuple[Path, str | None]:
    components = [_component("C10", 10, rotation), _component("C1", 1, rotation), _component("C2", 2, rotation)]
    classes = []
    class_address = None
    if existing_class:
        class_address = "pcb/class/existing"
        classes.append({
            "schema": "org.etch.pcb-resource", "version": VERSION, "address": class_address,
            "resource_type": "class", "ownership": "managed",
            "spec": {"name": "EXISTING", "class_kind": "component", "member_addresses": [value["address"] for value in components], "generated": False},
            "altium": {"object_kind": "IPCB_ObjectClass", "round_trip_required": True,
                       "properties": {"native_member_kind": 1, "native_member_names": None, "native_unique_id": "etch:" + class_address}},
            "ignore_changes": ["/altium/properties/native_unique_id"],
        })
    source = {
        "document_kind": "pcbdoc", "document_id": "fixture/packing",
        "native": {"path": "C:\\candidate\\Packing.PcbDoc", "sha256": "sha256:" + "1" * 64,
                   "provider_fingerprint": "sha256:" + "2" * 64},
        "policy_hash": "sha256:" + "3" * 64,
        "collections": {"components": components, "classes": classes},
        "loss_report": {"schema": "org.etch.design-loss-report", "version": VERSION, "complete": True,
                        "blockers": [], "reviewed_observe_only": []},
        "assets": {"schema": "org.etch.asset-index", "version": VERSION, "assets": []},
    }
    build_bundle(source, root)
    return root, class_address


def _intent(designators: list[str] | None = None, class_address: str | None = None) -> dict:
    membership = {"component_class_address": class_address} if class_address else {
        "designators": designators or ["C2", "C10", "C1"], "class_name": "AUDIO INITIAL",
    }
    extent = [-508_000, -254_000, 508_000, 254_000]
    return {
        "schema": INTENT_SCHEMA, "version": VERSION, "membership": membership,
        "room": {
            "name": "AUDIO INITIAL ROOM", "shape_kind": "rectangle",
            "rectangle_nm": [0, 0, 10_160_000, 5_080_000],
            "boundary_nm": [[0, 0], [10_160_000, 0], [10_160_000, 5_080_000], [0, 5_080_000]],
            "constraint_layer_id": 1, "constraint_layer_name": "eV6_TopLayer",
            "confinement_style": 0, "lock_components": False, "priority": 1, "enabled": True,
        },
        "arrangement": {
            "mode": "row-grid", "grid_nm": 254_000, "gap_nm": [508_000, 508_000],
            "margin_nm": [508_000, 508_000],
            "courtyard_bounds_nm_by_designator": {"C2": extent, "C1": extent, "C10": extent},
            "courtyard_source_hash": qualified_hash({"footprint": "C-0402", "bounds_nm": extent}),
        },
    }


def _resources(root: Path) -> dict[str, dict]:
    return {resource["address"]: resource for values in read_collections(root / "manifest.json", root).values() for resource in values}


def test_explicit_group_and_row_pack_are_deterministic_and_local(tmp_path: Path):
    observed, _ = _observed(tmp_path / "observed")
    first_intent = _intent()
    first = compile_grouping(observed, first_intent, tmp_path / "desired-a")
    reordered = deepcopy(first_intent)
    reordered["membership"]["designators"] = ["C10", "C1", "C2"]
    reordered["arrangement"]["courtyard_bounds_nm_by_designator"] = {
        key: reordered["arrangement"]["courtyard_bounds_nm_by_designator"][key] for key in ["C10", "C2", "C1"]
    }
    second = compile_grouping(observed, reordered, tmp_path / "desired-b")
    assert first["intent_hash"] == second["intent_hash"]
    assert first["desired_manifest_hash"] == second["desired_manifest_hash"]
    assert first["designators"] == ["C1", "C10", "C2"]
    assert [row["at_nm"] for row in first["placements"]] == [[1_016_000, 4_318_000], [2_540_000, 4_318_000], [4_064_000, 4_318_000]]
    assert first["determinism"] == {"order": "designator-ordinal", "seed": None, "optimizer": False, "legality_engine": None, "quality_score": None}
    verified = verify_bundle(tmp_path / "desired-a" / "manifest.json", tmp_path / "desired-a")
    assert verified["manifest_hash"] == first["desired_manifest_hash"]
    diff = diff_bundles(observed / "manifest.json", observed, tmp_path / "desired-a" / "manifest.json", tmp_path / "desired-a")
    assert {row["address"] for row in diff["changes"]} == {
        first["room_address"], first["component_class_address"],
        "pcb/component/c-00000000000000000001", "pcb/component/c-00000000000000000002", "pcb/component/c-00000000000000000010",
    }


def test_existing_component_class_can_drive_membership_without_class_rewrite(tmp_path: Path):
    observed, class_address = _observed(tmp_path / "observed", existing_class=True)
    intent = _intent(class_address=class_address)
    result = compile_grouping(observed, intent, tmp_path / "desired")
    assert result["component_class_address"] == class_address
    resources = _resources(tmp_path / "desired")
    assert resources[class_address] == _resources(observed)[class_address]


def test_grouping_fails_closed_on_overflow_nonorthogonal_rotation_and_unknown_fields(tmp_path: Path):
    observed, _ = _observed(tmp_path / "observed")
    overflow = _intent()
    overflow["room"]["rectangle_nm"] = [0, 0, 2_540_000, 1_270_000]
    overflow["room"]["boundary_nm"] = [[0, 0], [2_540_000, 0], [2_540_000, 1_270_000], [0, 1_270_000]]
    with pytest.raises(ValueError, match="GROUP_PACKING_OVERFLOW|margins leave no usable"):
        compile_grouping(observed, overflow, tmp_path / "overflow")
    rotated, _ = _observed(tmp_path / "rotated", rotation=45_000_000)
    with pytest.raises(ValueError, match="orthogonal"):
        compile_grouping(rotated, _intent(), tmp_path / "bad-rotation")
    unknown = _intent(); unknown["optimizer"] = "forbidden"
    with pytest.raises(ValueError, match="unknown fields"):
        compile_grouping(observed, unknown, tmp_path / "unknown")


def test_existing_room_priority_displacement_must_be_explicit_and_is_minimal(tmp_path: Path):
    observed, _ = _observed(tmp_path / "observed")
    existing_address = "pcb/room/existing"
    collections = read_collections(observed / "manifest.json", observed)
    collections["rooms"] = [{
        "schema": "org.etch.pcb-resource", "version": VERSION, "address": existing_address,
        "resource_type": "room", "ownership": "observe",
        "spec": {"name": "EXISTING ROOM", "priority": 1},
        "altium": {"object_kind": "IPCB_ConfinementConstraint", "round_trip_required": True, "properties": {}},
    }]
    source = {
        "document_kind": "pcbdoc", "document_id": "fixture/packing",
        "native": {"path": "C:\\candidate\\Packing.PcbDoc", "sha256": "sha256:" + "1" * 64,
                   "provider_fingerprint": "sha256:" + "2" * 64},
        "policy_hash": "sha256:" + "3" * 64, "collections": collections,
        "loss_report": {"schema": "org.etch.design-loss-report", "version": VERSION, "complete": True,
                        "blockers": [], "reviewed_observe_only": []},
        "assets": {"schema": "org.etch.asset-index", "version": VERSION, "assets": []},
    }
    rebuilt = tmp_path / "observed-with-room"
    build_bundle(source, rebuilt)
    intent = _intent()
    intent["room"]["priority_adjustments"] = [{"address": existing_address, "priority": 2}]
    result = compile_grouping(rebuilt, intent, tmp_path / "desired")
    adjusted = _resources(tmp_path / "desired")[existing_address]
    assert adjusted["ownership"] == "managed" and adjusted["spec"]["priority"] == 2
    assert result["room_priority_adjustments"] == [{"address": existing_address, "priority": 2}]
