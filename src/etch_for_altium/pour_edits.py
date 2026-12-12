"""Bind a declared pour plan (``<board>.pours.json`` from a compiled Board's ``pours()``) to a design.pcb.pull bundle.

The edited collections go through the normal design.pcb.plan / design.pcb.apply path (approval, backup, rollback,
receipt, close/reopen readback, second-plan no-op); poured copper stays native-derived (repour on apply). A declared
pour is matched to a pulled polygon by its etch address, then by name (an update keeps the pulled address); absent,
it is created as a managed IPCB_Polygon. Net and layer names resolve against the pulled nets and layer stack. The
polygon manager order becomes the declared pours (by order) followed by the other observed polygons in their pulled
order. Equal specs drop out, so a second run after apply has no edits. An undeclared polygon whose address the project
state owns (``owned``, POUR-WRITE1C) was removed from source and is dropped from the edit, so the plan deletes it; every
other undeclared polygon is left as it is. Ownership binds pulled polygons to state rows by fingerprint first, then
address (project_state.bind_polygons, POUR-WRITE1G): the pull mints its own addresses, the rows keep the declared ones."""
from __future__ import annotations

import copy
from typing import Any, Mapping

from . import project_state
from .design_plan import HALF_NATIVE_UNIT_NM
from .design.pours import MANAGER_ADDRESS, POUR_PLAN_SCHEMA

# The descriptive altium.properties the pull writes (pcb_mirror.py and its C# twin PcbMirrorCodec.cs): a created row
# must carry them verbatim, or the apply convergence check finds a non-empty second plan (POUR-WRITE1B4).
POLYGON_PROPERTIES = {"identity": "unique native name correlated from prior observation", "derived_result": None}
MANAGER_PROPERTIES = {
    "ordering_authority": "IPCB_Polygon.PourIndex ascending; numeric gaps are canonicalized away",
    "shelving_authority": "PCBInterfaces.IPCB_Polygon2 Shelve/UnShelve and GetState_Shelved; poured copper remains derived",
}

DECLARED_FIELDS = ("name", "layer_id", "layer_name", "net_address", "boundary", "enabled", "locked")


class PourBindError(ValueError):
    def __init__(self, code: str, message: str):
        super().__init__(f"{code}: {message}")
        self.code = code


def _rows(collections: dict[str, list[dict[str, Any]]], kind: str) -> list[dict[str, Any]]:
    return [row for rows in collections.values() for row in rows if row.get("resource_type") == kind]


def _same_on_grid(before: Any, after: Any, length: bool = False) -> bool:
    """Equal as design_plan diffs a pour (POURSUM1): an integer under a *_nm key within half a native unit of the
    other (design_plan._same_native_length, POURCONV1) is the same length; everything else compares exactly."""
    if before == after:
        return True
    if isinstance(before, dict) and isinstance(after, dict):
        return before.keys() == after.keys() and all(
            _same_on_grid(before[key], after[key], length or key.endswith("_nm")) for key in before)
    if isinstance(before, list) and isinstance(after, list):
        return len(before) == len(after) and all(_same_on_grid(b, a, length) for b, a in zip(before, after))
    numbers = [v for v in (before, after) if isinstance(v, int) and not isinstance(v, bool)]
    return length and len(numbers) == 2 and abs(numbers[0] - numbers[1]) <= HALF_NATIVE_UNIT_NM


def bind_pours(collections: dict[str, list[dict[str, Any]]], declared: dict[str, Any],
               owned: Mapping[str, dict[str, Any]] | set[str] | frozenset[str] = frozenset()) -> tuple[dict[str, list[dict[str, Any]]], dict[str, Any]]:
    """Return (edited copy of ``collections``, summary). ``collections`` itself is only read."""
    if declared.get("schema") != POUR_PLAN_SCHEMA:
        raise PourBindError("POUR_PLAN_INVALID", "not a declared pour file (schema org.etch.pcb-pour-plan)")
    out = copy.deepcopy(collections)
    polygons = out.setdefault("polygons", [])
    nets = {str(row["spec"].get("net_name", "")).lower(): row["address"] for row in _rows(out, "net")}
    stacks = _rows(out, "layer-stack")
    layers = {str(L.get("name", "")).lower(): L for L in (stacks[0]["spec"].get("layers", []) if stacks else [])}
    pulled = [row for row in polygons if row.get("resource_type") == "polygon"]
    by_address = {row["address"]: row for row in pulled}
    rows = dict(owned) if isinstance(owned, Mapping) else {a: {"address": a, "resource_type": "polygon"} for a in owned}
    declared_addresses = {item["address"] for item in declared.get("polygons", [])}
    _, moved = moved_rows(rows, declared.get("moved") or [], declared_addresses)
    renamed = {m["from"]: m["to"] for m in moved}  # bind to the rows as stored, then follow the moves
    held = {address: renamed.get(row_address, row_address)  # pulled -> row address
            for address, row_address in project_state.bind_polygons({row["address"]: row for row in polygons}, rows).items()}
    holder = {row_address: address for address, row_address in held.items()}

    def mine(address: str, item_address: str) -> bool:
        """Free, held by this item's row, or held by a row at its own pulled address that no declared item
        names (an owned-address set or a pre-1G row): never another declared item's pour."""
        row_address = held.get(address)
        return row_address is None or row_address == item_address or (row_address == address and row_address not in declared_addresses)

    created, updated, unchanged, adopted, order = [], [], [], [], []
    for item in declared.get("polygons", []):
        spec = item["spec"]
        net = nets.get(str(item["net_name"]).lower())
        if net is None:
            raise PourBindError("POUR_NET_UNKNOWN", f"pour {spec['name']!r}: net {item['net_name']!r} is not on the pulled board")
        layer = layers.get(str(spec["layer_name"]).lower())
        if layer is None or layer.get("role", "signal") != "signal":
            raise PourBindError("POUR_LAYER_INVALID", f"pour {spec['name']!r}: {spec['layer_name']!r} is not a signal layer of the pulled stack")
        want = {"name": spec["name"], "layer_id": layer["layer_id"], "layer_name": layer["name"], "net_address": net,
                "boundary": copy.deepcopy(spec["boundary"]), "enabled": spec["enabled"], "locked": spec["locked"]}
        row = by_address.get(holder.get(item["address"], item["address"]))
        if row is not None and not mine(row["address"], item["address"]):
            row = None  # that pulled polygon is another row's pour
        if row is None:
            named = [r for r in pulled if str(r["spec"].get("name", "")).lower() == spec["name"].lower()
                     and mine(r["address"], item["address"])]
            if len(named) > 1:
                raise PourBindError("POUR_AMBIGUOUS", f"pour {spec['name']!r} names {len(named)} polygons on the pulled board")
            row = named[0] if named else None
        if row is None:
            new = {"schema": "org.etch.pcb-resource", "version": _version(out), "address": item["address"],
                   "resource_type": "polygon", "ownership": "managed",
                   "spec": {**want, "pour_settings": copy.deepcopy(spec["pour_settings"])},
                   "altium": {"object_kind": "IPCB_Polygon", "round_trip_required": True,
                              "properties": dict(POLYGON_PROPERTIES)},
                   "ignore_changes": ["/altium/properties/derived_result"]}
            polygons.append(new)
            created.append(item["address"])
            order.append(item["address"])
            continue
        before = copy.deepcopy(row["spec"])
        row["spec"].update(want)
        row["spec"]["pour_settings"] = {**(before.get("pour_settings") or {}), **spec["pour_settings"]}
        changed = not _same_on_grid(before, row["spec"])
        if not changed:
            # POURSUM1: equal on the native grid (as design_plan compares) = no plan operation; keep the observed values
            # so the summary and the desired bundle agree with the plan.
            row["spec"] = before
        if changed:
            row["ownership"] = "managed"
            updated.append(row["address"])
        elif row["address"] not in held:
            # H220: a pour the source names becomes owned on the next apply; unchanged, the plan adopts it
            # (state-only row). Ownership never reads an old "etch:" unique id.
            row["ownership"] = "managed"
            adopted.append(row["address"])
        else:
            unchanged.append(row["address"])
        order.append(row["address"])
    removed = sorted(r["address"] for r in pulled if r["address"] in held and r["address"] not in order)
    if removed:
        polygons[:] = [row for row in polygons if row.get("address") not in removed]
        pulled = [r for r in pulled if r["address"] not in removed]
    managers = [row for row in polygons if row.get("resource_type") == "polygon-manager"]
    rest = [a for a in (managers[0]["spec"].get("order", []) if managers else []) if a not in order and a not in removed]
    rest += [r["address"] for r in pulled if r["address"] not in order and r["address"] not in rest]
    new_order = order + rest
    manager_changed = False
    if managers:
        if managers[0]["spec"].get("order") != new_order:
            managers[0]["spec"]["order"] = new_order
            managers[0]["ownership"] = "managed"
            manager_changed = True
    elif new_order:
        polygons.append({"schema": "org.etch.pcb-resource", "version": _version(out), "address": MANAGER_ADDRESS,
                         "resource_type": "polygon-manager", "ownership": "managed",
                         "spec": {"order": new_order, "shelved_polygon_addresses": []},
                         "altium": {"object_kind": "IPCB_Polygon collection", "round_trip_required": True,
                                    "properties": dict(MANAGER_PROPERTIES)}})
        manager_changed = True
    status = "planned" if created or updated or adopted or removed or manager_changed or moved else "no-change"
    return out, {"status": status, "created": created, "updated": updated, "unchanged": unchanged, "adopted": adopted,
                 "removed": removed, "moved": moved,
                 "order": new_order, "manager_changed": manager_changed}


def moved_rows(rows: dict[str, dict[str, Any]], moves: list[dict[str, Any]],
               declared_addresses: set[str]) -> tuple[dict[str, dict[str, Any]], list[dict[str, str]]]:
    """Apply a declared ``moved`` block to the state rows (POUR-MOVED1): each row at ``from`` is re-addressed to ``to``
    with its fingerprint, so the pour binds to its row and the plan has a "move" (state only) instead of create +
    remove. A move whose row is already at ``to`` (the run after the move) is a no-op. Refused: ``from`` still declared
    (POUR_MOVED_DECLARED), ``to`` not declared or no row at ``from`` or ``to`` (POUR_MOVED_UNKNOWN), a row at both
    (POUR_MOVED_CONFLICT). Returns (re-addressed copy of ``rows``, the moves that apply)."""
    out, applied = dict(rows), []
    for move in moves:
        old, new = move.get("from"), move.get("to")
        label = f"moved {move.get('from_name', old)!r} -> {move.get('to_name', new)!r}"
        if old in declared_addresses:
            raise PourBindError("POUR_MOVED_DECLARED", f"{label}: the from address is still declared; drop it or the moved block")
        if new not in declared_addresses:
            raise PourBindError("POUR_MOVED_UNKNOWN", f"{label}: the to address is not a declared pour")
        if old in out and new in out:
            raise PourBindError("POUR_MOVED_CONFLICT", f"{label}: the state owns both addresses")
        if old not in out:
            if new in out:
                continue  # already moved
            raise PourBindError("POUR_MOVED_UNKNOWN", f"{label}: the project state has no row at the from address")
        out[new] = {**out.pop(old), "address": new}
        applied.append({"from": old, "to": new})
    return out, applied


def _version(collections: dict[str, list[dict[str, Any]]]) -> Any:
    return next((row.get("version") for rows in collections.values() for row in rows
                 if row.get("schema") == "org.etch.pcb-resource"), 1)
