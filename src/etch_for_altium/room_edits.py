"""Turn a pcb.room.plan result into room and component-class edits of a design.pcb.pull bundle.

The edited collections go through the normal design.pcb.plan / design.pcb.apply path (one room writer: approval,
backup, rollback, receipt, close/reopen readback, second-plan no-op). This module only writes the computed room
shapes, mints new room and component-class resources the way the native mirror names them, and marks them managed."""
from __future__ import annotations

import copy
import hashlib
from typing import Any

PLAN_SCHEMA = "org.etch.pcb-room-plan"
SHAPE_FIELDS = ("boundary_nm", "shape_kind", "rectangle_nm")
# TClassMemberKind order in the Altium SDK (eClassMemberKind_Net = 0, eClassMemberKind_Component = 1); used only when
# the bundle has no component class to copy the native member kind from.
COMPONENT_MEMBER_KIND = 1


def mint(prefix: str, seed: str) -> str:
    """The native mirror's address scheme: prefix + first 20 hex digits of SHA-256(seed)."""
    return prefix + hashlib.sha256(seed.encode("utf-8")).hexdigest()[:20]


def _template(collections: dict[str, list[dict[str, Any]]]) -> dict[str, Any]:
    for rows in collections.values():
        for row in rows:
            if row.get("schema") == "org.etch.pcb-resource":
                return row
    raise ValueError("the pulled bundle has no pcb resources")


def _by_name(rows: list[dict[str, Any]], name: str, kind: str | None = None) -> list[dict[str, Any]]:
    return [row for row in rows if str(row["spec"].get("name", "")).lower() == name.lower()
            and (kind is None or row["spec"].get("class_kind") == kind)]


def apply_room_plan(collections: dict[str, list[dict[str, Any]]], plan: dict[str, Any]) -> dict[str, list[str]]:
    """Write a planned pcb.room.plan result into ``collections`` (edited in place). Returns the touched room and class
    addresses. Refuses a foreign or unplanned result, an update of a room missing from the bundle, a create of a room
    or class that already exists, a member designator without a component resource and the removal of a class a room
    is still bound to. A slice's class ``update``/``remove`` edits move members out of the old class; a ``remove`` room
    edit drops the room and moves the rooms below it up one priority place. An arrange plan's ``moves`` write the
    members' new poses (touched["components"]); a member whose pulled pose is not the plan's ``from`` is refused."""
    if plan.get("schema") != PLAN_SCHEMA:
        raise ValueError("not a pcb.room.plan result")
    if plan.get("status") != "planned":
        raise ValueError(f"room plan status is {plan.get('status')!r}, nothing to apply")
    template = _template(collections)
    rooms = collections.setdefault("rooms", [])
    classes = collections.setdefault("classes", [])
    components = {row["spec"].get("designator"): row for row in collections.get("components", [])}
    touched: dict[str, list[str]] = {"rooms": [], "classes": []}

    class_edits = plan.get("component_classes", [])
    for edit in class_edits:
        if edit.get("action", "create") in ("update", "remove"):
            _edit_class_members(classes, components, edit, touched)
    for edit in class_edits:
        if edit.get("action", "create") != "create":
            continue
        name = edit["name"]
        if _by_name(classes, name, "component"):
            raise ValueError(f"component class {name!r} already exists in the pulled bundle; pull again and re-plan")
        missing = [designator for designator in edit["members"] if designator not in components]
        if missing:
            raise ValueError(f"members without a component resource: {missing}")
        donor = next((row for row in classes if row["spec"].get("class_kind") == "component"), None)
        member_kind = donor["altium"]["properties"].get("native_member_kind") if donor else COMPONENT_MEMBER_KIND
        address = mint("pcb/class/", "component:" + name)
        classes.append({
            "schema": template["schema"], "version": template["version"], "address": address, "resource_type": "class",
            "ownership": "managed",
            "spec": {"name": name, "class_kind": "component",
                     "member_addresses": sorted(components[designator]["address"] for designator in edit["members"]),
                     "generated": False},
            "altium": {"object_kind": "IPCB_ObjectClass", "round_trip_required": True,
                       "properties": {"native_member_kind": member_kind, "native_member_names": None, "native_unique_id": ""}},
            "ignore_changes": ["/altium/properties/native_unique_id"],
        })
        touched["classes"].append(address)

    for edit in plan.get("rooms", []):
        name = edit["name"]
        matches = _by_name(rooms, name)
        if edit["action"] == "remove":
            if len(matches) != 1:
                raise ValueError(f"room {name!r} is {'missing' if not matches else 'ambiguous'} in the pulled bundle")
            gone = matches[0]
            rooms.remove(gone)
            # Altium keeps confinement priorities contiguous: every room below the removed one moves up one place.
            for existing in rooms:
                if int(existing["spec"].get("priority") or 0) > int(gone["spec"].get("priority") or 0):
                    existing["spec"]["priority"] = int(existing["spec"]["priority"]) - 1
                    existing["ownership"] = "managed"
                    if existing["address"] not in touched["rooms"]:
                        touched["rooms"].append(existing["address"])
            touched["rooms"].append(gone["address"])
            continue
        class_rows = _by_name(classes, edit["component_class"], "component")
        if len(class_rows) != 1:
            raise ValueError(f"component class {edit['component_class']!r} is {'missing' if not class_rows else 'ambiguous'} in the pulled bundle")
        class_address = class_rows[0]["address"]
        if edit["action"] == "update":
            if len(matches) != 1:
                raise ValueError(f"room {name!r} is {'missing' if not matches else 'ambiguous'} in the pulled bundle")
            row = matches[0]
            if row["spec"].get("component_class_address") != class_address:
                raise ValueError(f"room {name!r} is bound to another class in the pulled bundle; pull again and re-plan")
            for field in SHAPE_FIELDS:
                row["spec"][field] = copy.deepcopy(edit[field])
            row["ownership"] = "managed"
        elif edit["action"] == "create":
            if matches:
                raise ValueError(f"room {name!r} already exists in the pulled bundle; pull again and re-plan")
            donor = rooms[0] if rooms else None
            address = mint("pcb/room/", name)
            scope = f"InComponentClass('{class_rows[0]['spec']['name']}')"
            row = {
                "schema": template["schema"], "version": template["version"], "address": address, "resource_type": "room",
                "ownership": "managed",
                "spec": {"name": name, "component_class_address": class_address, "rule_addresses": [],
                         "boundary_nm": copy.deepcopy(edit["boundary_nm"]), "shape_kind": edit["shape_kind"],
                         "rectangle_nm": copy.deepcopy(edit["rectangle_nm"]),
                         "constraint_layer_id": edit["constraint_layer_id"], "constraint_layer_name": edit["constraint_layer_name"],
                         "confinement_style": edit["confinement_style"], "lock_components": edit["lock_components"],
                         "locked": edit["lock_components"],
                         "membership_rule": {"scope1": scope, "scope2": "All", "component_class_address": class_address},
                         "priority": 1, "enabled": edit["enabled"]},
                "altium": {"object_kind": "IPCB_ConfinementConstraint", "round_trip_required": True,
                           "properties": {"native_rule_kind": donor["altium"]["properties"].get("native_rule_kind") if donor else None,
                                          "native_unique_id": "", "scope_expression": scope, "native_storage": None,
                                          "component_placement": "observe-only"}},
                "ignore_changes": ["/altium/properties/native_unique_id", "/altium/properties/native_storage"],
            }
            # Altium inserts a new confinement rule at priority 1 and moves every existing room down one place
            # (live, 2026-12-09); the desired bundle must say the same or the second plan is not empty.
            for existing in rooms:
                existing["spec"]["priority"] = int(existing["spec"].get("priority") or 0) + 1
                existing["ownership"] = "managed"
                if existing["address"] not in touched["rooms"]:
                    touched["rooms"].append(existing["address"])
            rooms.append(row)
        else:
            raise ValueError(f"unknown room edit action {edit['action']!r}")
        touched["rooms"].append(row["address"])

    for edit in class_edits:
        if edit.get("action") != "remove":
            continue
        row = _single_class(classes, edit["name"])
        users = [room["spec"].get("name") for room in rooms if room["spec"].get("component_class_address") == row["address"]]
        if users:
            raise ValueError(f"component class {edit['name']!r} is still bound to room(s) {users}; remove the room in the same plan")
        classes.remove(row)
    if plan.get("moves"):
        touched["components"] = _move_members(collections, plan["moves"])
    return touched


def _single_class(classes: list[dict[str, Any]], name: str) -> dict[str, Any]:
    rows = _by_name(classes, name, "component")
    if len(rows) != 1:
        raise ValueError(f"component class {name!r} is {'missing' if not rows else 'ambiguous'} in the pulled bundle")
    return rows[0]


def _edit_class_members(classes: list[dict[str, Any]], components: dict[str, dict[str, Any]], edit: dict[str, Any],
                        touched: dict[str, list[str]]) -> None:
    """A slice's update/remove of an existing component class: apply the add/remove designator deltas to its member
    addresses (stale members without a component resource stay as they are) and mark it managed. A remove is only
    emptied here; the row is dropped after the room edits, once no room is bound to it."""
    row = _single_class(classes, edit["name"])
    missing = [designator for designator in [*edit.get("add", []), *edit.get("remove", [])] if designator not in components]
    if missing:
        raise ValueError(f"members without a component resource: {missing}")
    dropped = {components[designator]["address"] for designator in edit.get("remove", [])}
    members = [address for address in row["spec"].get("member_addresses", []) if address not in dropped]
    members += [components[designator]["address"] for designator in edit.get("add", [])]
    row["spec"]["member_addresses"] = sorted(set(members))
    row["ownership"] = "managed"
    if row["address"] not in touched["classes"]:
        touched["classes"].append(row["address"])


def _move_members(collections: dict[str, list[dict[str, Any]]], moves: list[dict[str, Any]]) -> list[str]:
    """An arrange plan's rigid member moves: write each ``to`` pose, refusing a missing/ambiguous designator or a
    component whose pulled pose is not the plan's ``from`` (the board changed since the plan)."""
    rows: dict[str, list[dict[str, Any]]] = {}
    for row in collections.get("components", []):
        rows.setdefault(row["spec"].get("designator"), []).append(row)
    moved = []
    for move in moves:
        matches = rows.get(move["designator"], [])
        if len(matches) != 1:
            raise ValueError(f"component {move['designator']!r} is {'missing' if not matches else 'ambiguous'} in the pulled bundle")
        spec = matches[0]["spec"]
        if [list(spec.get("at_nm") or []), spec.get("rotation_udeg")] != [list(move["from"]["at_nm"]), move["from"]["rotation_udeg"]]:
            raise ValueError(f"component {move['designator']!r} moved since the plan; pull again and re-plan")
        spec["at_nm"] = list(move["to"]["at_nm"])
        spec["rotation_udeg"] = move["to"]["rotation_udeg"]
        matches[0]["ownership"] = "managed"
        moved.append(matches[0]["address"])
    return moved
