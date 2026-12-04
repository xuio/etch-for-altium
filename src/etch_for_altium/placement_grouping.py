from __future__ import annotations

"""Compile explicit room grouping and optional deterministic row packing to IR v2.

This is declarative-source compilation, one of the two retained Python roles.
It never talks to Altium and never judges placement quality or legality.
"""

from copy import deepcopy
import hashlib
import json
from pathlib import Path
from typing import Any

from .design_merkle import VERSION, build_bundle, qualified_hash, read_collections, read_root_document


INTENT_SCHEMA = "org.etch.pcb-placement-group-intent"
REPORT_SCHEMA = "org.etch.pcb-placement-group-compilation"
NATIVE_COORDINATE_QUANTUM_NM = 2_540


def _only(value: dict[str, Any], allowed: set[str], context: str) -> None:
    unknown = sorted(set(value) - allowed)
    if unknown:
        raise ValueError(f"{context} has unknown fields: {', '.join(unknown)}")


def _required_text(value: dict[str, Any], name: str, context: str) -> str:
    result = value.get(name)
    if not isinstance(result, str) or not result:
        raise ValueError(f"{context}.{name} must be a nonempty string")
    return result


def _integer(value: Any, context: str, *, minimum: int | None = None) -> int:
    if not isinstance(value, int) or isinstance(value, bool):
        raise ValueError(f"{context} must be an integer")
    if minimum is not None and value < minimum:
        raise ValueError(f"{context} must be at least {minimum}")
    return value


def _pair(value: Any, context: str, *, positive: bool = False) -> list[int]:
    if not isinstance(value, list) or len(value) != 2:
        raise ValueError(f"{context} must contain two integers")
    result = [_integer(item, f"{context}[{index}]", minimum=1 if positive else None) for index, item in enumerate(value)]
    return result


def _qualified(value: Any) -> bool:
    return isinstance(value, str) and value.startswith("sha256:") and len(value) == 71 and all(char in "0123456789abcdef" for char in value[7:])


def _mint(prefix: str, seed: str) -> str:
    return prefix + hashlib.sha256(seed.encode("utf-8")).hexdigest()[:20]


def _resource(address: str, resource_type: str, spec: dict[str, Any], object_kind: str, properties: dict[str, Any]) -> dict[str, Any]:
    return {
        "schema": "org.etch.pcb-resource", "version": VERSION, "address": address,
        "resource_type": resource_type, "ownership": "managed", "spec": spec,
        "altium": {"object_kind": object_kind, "round_trip_required": True, "properties": properties},
    }


def _index(collections: dict[str, list[dict[str, Any]]]) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for resources in collections.values():
        for resource in resources:
            address = resource.get("address")
            if not isinstance(address, str) or not address or address in result:
                raise ValueError(f"observed bundle contains an invalid or duplicate resource address: {address!r}")
            result[address] = resource
    return result


def _upsert(collections: dict[str, list[dict[str, Any]]], name: str, resource: dict[str, Any]) -> None:
    address = resource["address"]
    values = [value for value in collections.setdefault(name, []) if value.get("address") != address]
    values.append(resource)
    collections[name] = sorted(values, key=lambda value: str(value["address"]))


def _canonical_intent(value: dict[str, Any]) -> dict[str, Any]:
    result = deepcopy(value)
    membership = result.get("membership")
    if isinstance(membership, dict) and isinstance(membership.get("designators"), list):
        membership["designators"] = sorted(membership["designators"])
    arrangement = result.get("arrangement")
    if isinstance(arrangement, dict) and isinstance(arrangement.get("courtyard_bounds_nm_by_designator"), dict):
        arrangement["courtyard_bounds_nm_by_designator"] = {
            key: arrangement["courtyard_bounds_nm_by_designator"][key]
            for key in sorted(arrangement["courtyard_bounds_nm_by_designator"])
        }
    return result


def _rectangle(room: dict[str, Any]) -> tuple[list[list[int]], list[int]]:
    shape = _required_text(room, "shape_kind", "room")
    boundary_value = room.get("boundary_nm")
    if not isinstance(boundary_value, list) or len(boundary_value) < 3:
        raise ValueError("room.boundary_nm must contain at least three points")
    boundary = [_pair(point, f"room.boundary_nm[{index}]") for index, point in enumerate(boundary_value)]
    for point in boundary:
        if any(coordinate % NATIVE_COORDINATE_QUANTUM_NM for coordinate in point):
            raise ValueError("room boundary coordinates must lie on Altium's 2540 nm native lattice")
    if shape == "polygon":
        if room.get("rectangle_nm") is not None:
            raise ValueError("polygon rooms must not declare rectangle_nm")
        return boundary, []
    if shape != "rectangle":
        raise ValueError("room.shape_kind must be rectangle or polygon")
    bounds = room.get("rectangle_nm")
    if not isinstance(bounds, list) or len(bounds) != 4:
        raise ValueError("rectangle rooms require four rectangle_nm integers")
    rectangle = [_integer(item, f"room.rectangle_nm[{index}]") for index, item in enumerate(bounds)]
    if rectangle[0] >= rectangle[2] or rectangle[1] >= rectangle[3]:
        raise ValueError("room.rectangle_nm must have positive area")
    expected = {
        (rectangle[0], rectangle[1]), (rectangle[2], rectangle[1]),
        (rectangle[2], rectangle[3]), (rectangle[0], rectangle[3]),
    }
    if len(boundary) != 4 or set(map(tuple, boundary)) != expected:
        raise ValueError("rectangle room boundary_nm must be the four rectangle_nm corners")
    return boundary, rectangle


def _rotated_bounds(bounds: list[int], rotation_udeg: int, context: str) -> tuple[int, int, int, int]:
    if len(bounds) != 4 or any(not isinstance(item, int) or isinstance(item, bool) for item in bounds):
        raise ValueError(f"{context} must contain four integer bounds")
    if bounds[0] >= bounds[2] or bounds[1] >= bounds[3]:
        raise ValueError(f"{context} must have positive area")
    if rotation_udeg % 90_000_000:
        raise ValueError(f"{context} requires an orthogonal observed rotation for deterministic integer packing")
    quarter = (rotation_udeg // 90_000_000) % 4
    def rotate(x: int, y: int) -> tuple[int, int]:
        return ((x, y), (-y, x), (-x, -y), (y, -x))[quarter]
    points = [rotate(x, y) for x in (bounds[0], bounds[2]) for y in (bounds[1], bounds[3])]
    return min(x for x, _ in points), min(y for _, y in points), max(x for x, _ in points), max(y for _, y in points)


def _ceil_grid(value: int, grid: int) -> int:
    return -((-value) // grid) * grid


def _floor_grid(value: int, grid: int) -> int:
    return (value // grid) * grid


def _pack(components: list[dict[str, Any]], room_bounds: list[int], arrangement: dict[str, Any]) -> list[dict[str, Any]]:
    _only(arrangement, {"mode", "grid_nm", "gap_nm", "margin_nm", "courtyard_bounds_nm_by_designator", "courtyard_source_hash"}, "arrangement")
    if arrangement.get("mode") != "row-grid":
        raise ValueError("arrangement.mode must be row-grid")
    grid = _integer(arrangement.get("grid_nm"), "arrangement.grid_nm", minimum=NATIVE_COORDINATE_QUANTUM_NM)
    if grid % NATIVE_COORDINATE_QUANTUM_NM:
        raise ValueError("arrangement.grid_nm must be a multiple of Altium's 2540 nm native lattice")
    gap_x, gap_y = _pair(arrangement.get("gap_nm"), "arrangement.gap_nm", positive=True)
    margin_x, margin_y = _pair(arrangement.get("margin_nm"), "arrangement.margin_nm", positive=True)
    source_hash = arrangement.get("courtyard_source_hash")
    if not _qualified(source_hash):
        raise ValueError("arrangement.courtyard_source_hash must be a qualified lowercase SHA-256")
    declared = arrangement.get("courtyard_bounds_nm_by_designator")
    if not isinstance(declared, dict):
        raise ValueError("arrangement.courtyard_bounds_nm_by_designator must be an object")
    designators = [str(component["spec"]["designator"]) for component in components]
    if set(declared) != set(designators):
        raise ValueError("courtyard bounds must be declared exactly once for every grouped designator")
    left, bottom, right, top = room_bounds
    usable_left, usable_bottom = left + margin_x, bottom + margin_y
    usable_right, usable_top = right - margin_x, top - margin_y
    if usable_left >= usable_right or usable_bottom >= usable_top:
        raise ValueError("room margins leave no usable packing area")
    cursor_x = usable_left
    row_top = usable_top
    row_bottom: int | None = None
    placements: list[dict[str, Any]] = []
    for component in sorted(components, key=lambda value: str(value["spec"]["designator"])):
        spec = component["spec"]
        designator = str(spec["designator"])
        rotation = _integer(spec.get("rotation_udeg"), f"component {designator} rotation_udeg") % 360_000_000
        rel_left, rel_bottom, rel_right, rel_top = _rotated_bounds(declared[designator], rotation, f"courtyard {designator}")
        anchor_x = _ceil_grid(cursor_x - rel_left, grid)
        anchor_y = _floor_grid(row_top - rel_top, grid)
        actual_left, actual_bottom = anchor_x + rel_left, anchor_y + rel_bottom
        actual_right, actual_top = anchor_x + rel_right, anchor_y + rel_top
        if actual_right > usable_right and cursor_x != usable_left:
            if row_bottom is None:
                raise AssertionError("row packing lost row state")
            cursor_x = usable_left
            row_top = _floor_grid(row_bottom - gap_y, grid)
            row_bottom = None
            anchor_x = _ceil_grid(cursor_x - rel_left, grid)
            anchor_y = _floor_grid(row_top - rel_top, grid)
            actual_left, actual_bottom = anchor_x + rel_left, anchor_y + rel_bottom
            actual_right, actual_top = anchor_x + rel_right, anchor_y + rel_top
        if actual_left < usable_left or actual_right > usable_right or actual_bottom < usable_bottom or actual_top > usable_top:
            raise ValueError(f"GROUP_PACKING_OVERFLOW: {designator} does not fit inside the declared room margins")
        spec["at_nm"] = [anchor_x, anchor_y]
        component["ownership"] = "managed"
        placements.append({
            "address": component["address"], "designator": designator, "at_nm": [anchor_x, anchor_y],
            "rotation_udeg": rotation, "side": spec["side"], "locked": spec["locked"],
            "courtyard_bounds_nm": [actual_left, actual_bottom, actual_right, actual_top],
        })
        cursor_x = actual_right + gap_x
        row_bottom = actual_bottom if row_bottom is None else min(row_bottom, actual_bottom)
    return placements


def compile_grouping(observed_root: Path, intent: dict[str, Any], output_root: Path) -> dict[str, Any]:
    _only(intent, {"schema", "version", "membership", "room", "arrangement"}, "intent")
    if intent.get("schema") != INTENT_SCHEMA or intent.get("version") != VERSION:
        raise ValueError("unsupported placement-group intent schema/version")
    if output_root.exists() and any(output_root.iterdir()):
        raise ValueError("desired output directory must be absent or empty")
    manifest_path = observed_root / "manifest.json"
    collections = deepcopy(read_collections(manifest_path, observed_root))
    manifest = json.loads(manifest_path.read_bytes())
    loss = read_root_document(manifest_path, observed_root, "loss")
    if loss.get("complete") is not True or loss.get("blockers"):
        raise ValueError("observed bundle has a nonempty loss report and is not safe for grouping")
    assets = read_root_document(manifest_path, observed_root, "assets")
    resources = _index(collections)

    membership = intent.get("membership")
    if not isinstance(membership, dict):
        raise ValueError("intent.membership must be an object")
    _only(membership, {"designators", "component_class_address", "class_name"}, "membership")
    explicit = membership.get("designators")
    class_address_value = membership.get("component_class_address")
    if (explicit is None) == (class_address_value is None):
        raise ValueError("membership must declare exactly one of designators or component_class_address")
    components_by_designator: dict[str, dict[str, Any]] = {}
    for resource in resources.values():
        if resource.get("resource_type") != "component":
            continue
        designator = resource.get("spec", {}).get("designator")
        if not isinstance(designator, str) or not designator:
            continue
        key = designator.casefold()
        if key in components_by_designator:
            raise ValueError(f"component designator is ambiguous: {designator}")
        components_by_designator[key] = resource

    if explicit is not None:
        if not isinstance(explicit, list) or not explicit or any(not isinstance(value, str) or not value for value in explicit):
            raise ValueError("membership.designators must be a nonempty string array")
        folded = [value.casefold() for value in explicit]
        if len(folded) != len(set(folded)):
            raise ValueError("membership.designators contains duplicates")
        missing = sorted(value for value in explicit if value.casefold() not in components_by_designator)
        if missing:
            raise ValueError(f"group components are absent from the observed bundle: {', '.join(missing)}")
        components = sorted((deepcopy(components_by_designator[value.casefold()]) for value in explicit), key=lambda value: str(value["spec"]["designator"]))
        class_name = _required_text(membership, "class_name", "membership")
        class_address = _mint("pcb/class/", "component:" + class_name)
        for resource in resources.values():
            if resource.get("resource_type") == "class" and str(resource.get("spec", {}).get("name", "")).casefold() == class_name.casefold() and resource.get("address") != class_address:
                raise ValueError(f"component class name is ambiguous: {class_name}")
        prior_class = resources.get(class_address)
        if prior_class is not None and prior_class.get("ownership") != "managed":
            raise ValueError("an unmanaged native class already occupies the deterministic group address")
        class_resource = _resource(class_address, "class", {
            "name": class_name, "class_kind": "component",
            "member_addresses": sorted(component["address"] for component in components), "generated": False,
        }, "IPCB_ObjectClass", {"native_member_kind": 1, "native_member_names": None, "native_unique_id": "etch:" + class_address})
        class_resource["ignore_changes"] = ["/altium/properties/native_unique_id"]
        _upsert(collections, "classes", class_resource)
        resources[class_address] = class_resource
    else:
        class_address = _required_text(membership, "component_class_address", "membership")
        class_resource = resources.get(class_address)
        if class_resource is None or class_resource.get("resource_type") != "class" or class_resource.get("spec", {}).get("class_kind") != "component":
            raise ValueError("membership.component_class_address does not resolve to a component class")
        members = class_resource.get("spec", {}).get("member_addresses")
        if not isinstance(members, list) or not members:
            raise ValueError("the selected component class has no members")
        components = []
        for address in members:
            component = resources.get(address)
            if component is None or component.get("resource_type") != "component":
                raise ValueError(f"component class member does not resolve: {address}")
            components.append(deepcopy(component))
        components.sort(key=lambda value: str(value["spec"]["designator"]))

    room = intent.get("room")
    if not isinstance(room, dict):
        raise ValueError("intent.room must be an object")
    _only(room, {"name", "boundary_nm", "shape_kind", "rectangle_nm", "constraint_layer_id", "constraint_layer_name", "confinement_style", "lock_components", "priority", "enabled", "priority_adjustments"}, "room")
    room_name = _required_text(room, "name", "room")
    boundary, rectangle = _rectangle(room)
    layer_id = _integer(room.get("constraint_layer_id"), "room.constraint_layer_id", minimum=1)
    layer_name = _required_text(room, "constraint_layer_name", "room")
    style = _integer(room.get("confinement_style"), "room.confinement_style", minimum=0)
    lock_components = room.get("lock_components")
    enabled = room.get("enabled")
    if not isinstance(lock_components, bool) or not isinstance(enabled, bool):
        raise ValueError("room.lock_components and room.enabled must be booleans")
    priority = _integer(room.get("priority"), "room.priority", minimum=1)
    room_address = _mint("pcb/room/", room_name)
    for resource in resources.values():
        if resource.get("resource_type") == "room" and str(resource.get("spec", {}).get("name", "")).casefold() == room_name.casefold() and resource.get("address") != room_address:
            raise ValueError(f"room name is ambiguous: {room_name}")
    prior_room = resources.get(room_address)
    if prior_room is not None and prior_room.get("ownership") != "managed":
        raise ValueError("an unmanaged native room already occupies the deterministic group address")
    bound_rules = deepcopy(prior_room.get("spec", {}).get("rule_addresses", [])) if prior_room else []
    class_name = str(class_resource["spec"]["name"])
    room_resource = _resource(room_address, "room", {
        "name": room_name, "component_class_address": class_address, "boundary_nm": boundary,
        "shape_kind": room["shape_kind"], "rectangle_nm": rectangle if rectangle else None,
        "constraint_layer_id": layer_id, "constraint_layer_name": layer_name,
        "confinement_style": style, "lock_components": lock_components, "locked": lock_components,
        "membership_rule": {"scope1": f"InComponentClass('{class_name}')", "scope2": "All", "component_class_address": class_address},
        "rule_addresses": bound_rules, "priority": priority, "enabled": enabled,
    }, "IPCB_ConfinementConstraint", {
        "native_rule_kind": 22, "native_unique_id": "etch:" + room_address,
        "scope_expression": f"InComponentClass('{class_name}')", "native_storage": None,
        "component_placement": "observe-only",
    })
    room_resource["ignore_changes"] = ["/altium/properties/native_unique_id", "/altium/properties/native_storage"]
    _upsert(collections, "rooms", room_resource)
    resources[room_address] = room_resource

    priority_adjustments = room.get("priority_adjustments", [])
    if not isinstance(priority_adjustments, list):
        raise ValueError("room.priority_adjustments must be an array")
    adjusted_rooms: list[dict[str, Any]] = []
    seen_adjustments: set[str] = set()
    for index, adjustment in enumerate(priority_adjustments):
        if not isinstance(adjustment, dict):
            raise ValueError(f"room.priority_adjustments[{index}] must be an object")
        _only(adjustment, {"address", "priority"}, f"room.priority_adjustments[{index}]")
        address = _required_text(adjustment, "address", f"room.priority_adjustments[{index}]")
        if address == room_address or address in seen_adjustments:
            raise ValueError("room.priority_adjustments must name distinct pre-existing rooms")
        target = resources.get(address)
        if target is None or target.get("resource_type") != "room":
            raise ValueError(f"room priority adjustment does not resolve to an observed room: {address}")
        desired_priority = _integer(adjustment.get("priority"), f"room.priority_adjustments[{index}].priority", minimum=1)
        target = deepcopy(target)
        target["ownership"] = "managed"
        target["spec"]["priority"] = desired_priority
        _upsert(collections, "rooms", target)
        resources[address] = target
        adjusted_rooms.append({"address": address, "priority": desired_priority})
        seen_adjustments.add(address)

    placements: list[dict[str, Any]] = []
    arrangement = intent.get("arrangement")
    if arrangement is not None:
        if not isinstance(arrangement, dict) or not rectangle:
            raise ValueError("optional arrangement requires an object and a rectangular room")
        placements = _pack(components, rectangle, arrangement)
    for component in components:
        spec = component["spec"]
        addresses = sorted(set(spec.get("room_addresses") or []) | {room_address})
        spec["room_addresses"] = addresses
        spec["room_address"] = addresses[0] if len(addresses) == 1 else None
        _upsert(collections, "components", component)

    source = {
        "document_kind": manifest["document_kind"], "document_id": manifest["document_id"],
        "native": manifest["native"], "policy_hash": manifest["policy_hash"], "collections": collections,
        "loss_report": loss, "assets": assets,
    }
    built = build_bundle(source, output_root)
    normalized_intent = _canonical_intent(intent)
    report = {
        "schema": REPORT_SCHEMA, "version": VERSION, "status": "compiled",
        "observed_manifest_hash": manifest["content_hash"], "intent_hash": qualified_hash(normalized_intent),
        "desired_manifest_hash": built["manifest"]["content_hash"], "room_address": room_address,
        "component_class_address": class_address,
        "designators": sorted(str(component["spec"]["designator"]) for component in components),
        "arrangement_mode": None if arrangement is None else "row-grid", "placements": placements,
        "courtyard_source_hash": None if arrangement is None else arrangement["courtyard_source_hash"],
        "room_priority_adjustments": adjusted_rooms,
        "determinism": {"order": "designator-ordinal", "seed": None, "optimizer": False, "legality_engine": None, "quality_score": None},
        "authority": "declarative Python desired-IR compiler; native room/component writers, DRC and captures remain authoritative",
    }
    report["content_hash"] = qualified_hash(report)
    return report


def write_report(path: Path, report: dict[str, Any]) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(report, ensure_ascii=False, indent=2, sort_keys=True) + "\n", encoding="utf-8")
