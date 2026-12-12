"""Project state file (OWN-1, owner H165): ownership of design.pcb resources lives in `<project dir>/.etch/state.json`.

etch identifies a managed object by its stable address plus a state row (address -> native id, readable name,
last-applied hash), the way Terraform does, instead of writing an "etch:" marker into the native object. Only the
kinds in STATE_BACKED use the state; every other kind keeps its marker until OWN-6.

Twin of Etch.ProviderData.ProjectStateCore.
"""
from __future__ import annotations

import json
from copy import deepcopy
from pathlib import Path
from typing import Any

from . import native_units
from .design_merkle import canonical_bytes, qualified_hash

SCHEMA = "org.etch.project-state"
# 1.1.0 (AUTH2F, M3): board-rule rows. This build reads 1.0.0 and 1.1.0 and always writes 1.1.0; a build from before
# 1.1.0 refuses a 1.1.0 file (PROJECT_STATE_INVALID), so the etch CLI and the host plugin are updated together.
VERSION = "1.1.0"
READABLE_VERSIONS = ("1.0.0", VERSION)
# Kinds whose ownership is stored in the state file only (no "etch:" UniqueID marker is written for them).
# A polygon (pour, POUR-WRITE1C / H210 P2) is keyed by its address; its row is the fingerprint (name + last-applied hash).
STATE_BACKED = frozenset({"layer-stack", "polygon", "room"})
# A board design rule etch created on `etch board apply` (AUTH2, H254 authority): a record only, never a design.pcb
# resource, so it is not in STATE_BACKED (the design plan ignores it). etch removes a board rule only when its row is
# here (or the file names it under remove_rules); a rule without a row is native or user-made and stays.
BOARD_RULE = "board-rule"
RECORDED_KINDS = STATE_BACKED | {BOARD_RULE}
STATE_DIRECTORY = ".etch"
STATE_FILE = "state.json"


def default_state_path(pcbdoc_path: str | Path) -> Path:
    """`<project dir>/.etch/state.json`: the nearest directory at or above the PcbDoc that holds a .PrjPcb (up to
    three levels), else the PcbDoc's own directory."""
    start = Path(pcbdoc_path).parent
    directory = start
    for _ in range(4):
        if any(directory.glob("*.PrjPcb")):
            return directory / STATE_DIRECTORY / STATE_FILE
        if directory.parent == directory:
            break
        directory = directory.parent
    return start / STATE_DIRECTORY / STATE_FILE


def empty_state() -> dict[str, Any]:
    return {"schema": SCHEMA, "version": VERSION, "serial": 0, "resources": []}


def validate(state: dict[str, Any]) -> dict[str, Any]:
    if not isinstance(state, dict) or state.get("schema") != SCHEMA:
        raise ValueError("PROJECT_STATE_INVALID: unsupported project state schema or version")
    if state.get("version") not in READABLE_VERSIONS:
        raise ValueError(f"PROJECT_STATE_INVALID: project state version {state.get('version')!r} is not one this etch "
                         f"reads ({', '.join(READABLE_VERSIONS)}); a newer etch wrote it: update the etch CLI and the "
                         "host plugin together")
    # B12: a JSON integer (bool is an int subclass in Python, never a number in JSON or in the C# twin).
    serial = state.get("serial")
    if not isinstance(serial, int) or isinstance(serial, bool) or serial < 0 or not isinstance(state.get("resources"), list):
        raise ValueError("PROJECT_STATE_INVALID: serial must be a non-negative integer and resources a list")
    seen: set[str] = set()
    for row in state["resources"]:
        address = row.get("address") if isinstance(row, dict) else None
        if not isinstance(address, str) or not address or address in seen:
            raise ValueError("PROJECT_STATE_INVALID: every resource row needs a unique address")
        if row.get("resource_type") not in RECORDED_KINDS or row.get("ownership") != "managed":
            raise ValueError(f"PROJECT_STATE_INVALID: row {address} must be a managed state-backed resource")
        if row.get("resource_type") == BOARD_RULE:
            _check_board_rule_row(row, address)
        seen.add(address)
    return state


def _check_board_rule_row(row: dict[str, Any], address: str) -> None:
    """AUTH2F L4: a board-rule row has a non-empty name and pcb, a fingerprint and the address they give."""
    name, pcb, fingerprint = row.get("name"), row.get("pcb"), row.get("fingerprint")
    if not (isinstance(name, str) and name and isinstance(pcb, str) and pcb and isinstance(fingerprint, str)
            and fingerprint and address == f"{BOARD_RULE}/{pcb}/{name}"):
        raise ValueError(f"PROJECT_STATE_INVALID: board-rule row {address} needs a name, pcb and fingerprint and "
                         "the address board-rule/<pcb>/<name>")


def load(path: str | Path | None) -> dict[str, Any]:
    """The state at `path`; a missing file is the empty state (serial 0)."""
    if path is None or not Path(path).is_file():
        return empty_state()
    return validate(json.loads(Path(path).read_text(encoding="utf-8")))


def canonical(state: dict[str, Any]) -> str:
    """The file text: design_merkle canonical JSON (NFC, sorted keys, the C# escapes) with the root content_hash,
    byte-equal to the C# twin ProjectStateCore.Write (AUTH2F L1); always the current VERSION."""
    body = {key: value for key, value in state.items() if key != "content_hash"}
    body["version"] = VERSION
    body["resources"] = sorted(body["resources"], key=lambda row: row["address"])
    body["content_hash"] = qualified_hash(body)
    return canonical_bytes(body, keep_content_hash=True).decode("utf-8", "surrogatepass") + "\n"


def write(path: str | Path, state: dict[str, Any]) -> str:
    """Writes the canonical state (temp file + replace) and returns its content hash."""
    text = canonical(validate(state))
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name(target.name + ".tmp")
    temporary.write_bytes(text.encode("utf-8", "surrogatepass"))
    temporary.replace(target)
    return json.loads(text)["content_hash"]


def state_hash(state: dict[str, Any]) -> str:
    return json.loads(canonical(state))["content_hash"]


def native_id(resource: dict[str, Any]) -> str | None:
    value = ((resource.get("altium") or {}).get("properties") or {}).get("native_unique_id")
    return value if isinstance(value, str) and value else None


def overlay(observed: dict[str, dict[str, Any]], state: dict[str, Any]) -> tuple[dict[str, dict[str, Any]], list[str]]:
    """Observed index with ownership read from the state (state-backed kinds only).

    A state row makes its observed resource managed when the native id still matches (a row without a native id,
    such as the singleton layer stack, matches by address). A state-backed resource the pull reports managed from
    an "etch:" marker without a state row is imported in memory: it stays managed for this plan and is listed so
    apply can refuse until `state_import` wrote its row. Returns (index, imported addresses).
    """
    rows = {row["address"]: row for row in state.get("resources", [])}
    pours = bind_polygons(observed, rows)
    index: dict[str, dict[str, Any]] = {}
    imported: list[str] = []
    for address, resource in observed.items():
        kind = resource.get("resource_type")
        if kind not in STATE_BACKED:
            index[address] = resource
            continue
        row = rows.get(pours[address]) if address in pours else None if kind == "polygon" else rows.get(address)
        if row is not None and (row.get("native_id") is None or row.get("native_id") == native_id(resource)):
            if resource.get("ownership") != "managed":
                resource = deepcopy(resource)
                resource["ownership"] = "managed"
        elif resource.get("ownership") == "managed":
            imported.append(address)
        index[address] = resource
    return index, sorted(imported)


def polygon_fingerprint(resource: dict[str, Any]) -> str:
    """A pour's identity (H165/H166, POUR-WRITE1E): net + layer + outline; never its name or address.
    Outline lengths (*_nm) count on the native grid (2.54 nm, POURCONV1): a declared 8000000 nm vertex reads back as
    7999999 nm and is the same pour (design_plan._same_native_length agrees); a read-back value snaps to itself."""
    spec = resource.get("spec") or {}
    return qualified_hash({"net_address": spec.get("net_address"), "layer_id": spec.get("layer_id"),
                           "boundary": _snap_native_lengths(spec.get("boundary"), False)})


def _legacy_polygon_fingerprint(resource: dict[str, Any]) -> str:
    """The fingerprint before POURCONV1 (raw *_nm, no grid snap). A state row written then still binds through it
    (bind_polygons) when the plugin's read-back value does not snap to itself; every state write re-keys it (after_apply)."""
    spec = resource.get("spec") or {}
    return qualified_hash({"net_address": spec.get("net_address"), "layer_id": spec.get("layer_id"), "boundary": spec.get("boundary")})


def _snap_native_lengths(node: Any, length: bool) -> Any:
    """Every integer under a *_nm key rounded to the nearest native coordinate and back (twin of
    ProjectStateCore.SnapNativeLengths); values beyond the coordinate range stay as they are."""
    if isinstance(node, dict):
        return {key: _snap_native_lengths(value, length or key.endswith("_nm")) for key, value in node.items()}
    if isinstance(node, list):
        return [_snap_native_lengths(value, length) for value in node]
    if length and isinstance(node, int) and not isinstance(node, bool):
        if abs(node) > 10**12:
            return node  # beyond LengthCore.MaxNm: unchanged, as in C# (POURCONV3 LOW-2)
        coord = native_units.nm_to_coord(node)
        return native_units.coord_to_nm(coord) if abs(coord) <= 2**31 - 1 else node
    return node


def _row(resource: dict[str, Any], address: str | None = None) -> dict[str, Any]:
    spec = resource.get("spec") or {}
    name = spec.get("name") if isinstance(spec.get("name"), str) else None
    row = {"address": address or resource["address"], "resource_type": resource["resource_type"], "ownership": "managed",
           "native_id": native_id(resource), "name": name, "last_applied_hash": qualified_hash(resource)}
    if resource["resource_type"] == "polygon":
        row["fingerprint"] = polygon_fingerprint(resource)
    return row


def _pour_order(index: dict[str, dict[str, Any]]) -> dict[str, int]:
    managers = [r for r in index.values() if r.get("resource_type") == "polygon-manager"]
    return {a: i for i, a in enumerate((managers[0].get("spec") or {}).get("order") or [])} if managers else {}


def bind_polygons(observed: dict[str, dict[str, Any]], rows: dict[str, dict[str, Any]]) -> dict[str, str]:
    """Observed polygon address -> state row address (H215/H220, POUR-WRITE1G): by fingerprint first, then by address.
    A row keyed by a polygon's legacy raw-outline fingerprint (POURCONV2) keeps that polygon: legacy rows bind first,
    then grid-keyed rows (POURCONV3); within each pass equal fingerprints pair up in pour order with the rows in address order. A polygon held by one row
    is never taken by another. The pull stays a pure board read; plan (overlay), ownership, removal and
    after_apply all bind through this one step (C# twin ProjectStateCore.BindPolygons)."""
    order = _pour_order(observed)
    polygons = sorted((a for a, r in observed.items() if r.get("resource_type") == "polygon"),
                      key=lambda a: (order.get(a, len(order)), a))
    free = sorted(a for a, r in rows.items() if r.get("resource_type") == "polygon")
    bound: dict[str, str] = {}
    grid = {address: polygon_fingerprint(observed[address]) for address in polygons}
    for legacy_pass in (True, False):  # a row keyed before POURCONV1 (raw outline) first; after_apply re-keys it
        for address in polygons:
            if address in bound:
                continue
            fingerprint = _legacy_polygon_fingerprint(observed[address]) if legacy_pass else grid[address]
            if legacy_pass and fingerprint == grid[address]:
                continue
            match = next((a for a in free if rows[a].get("fingerprint") == fingerprint), None)
            if match is not None:
                bound[address] = match
                free.remove(match)
    for address in polygons:
        if address not in bound and address in free:
            bound[address] = address
            free.remove(address)
    return bound


def rekey_legacy_rows(rows: dict[str, dict[str, Any]], observed: dict[str, dict[str, Any]]) -> int:
    """Every polygon row bound (bind_polygons) through its polygon's legacy raw-outline fingerprint gets the grid
    fingerprint in place, untouched pours too (POURCONV3; C# twin ProjectStateCore.RekeyLegacyRows). Returns the count."""
    count = 0
    for address, row_address in bind_polygons(observed, rows).items():
        fingerprint = polygon_fingerprint(observed[address])
        if rows[row_address].get("fingerprint") not in (None, fingerprint) \
                and rows[row_address].get("fingerprint") == _legacy_polygon_fingerprint(observed[address]):
            rows[row_address] = {**rows[row_address], "fingerprint": fingerprint}
            count += 1
    return count


def _bind_pours(plan: dict[str, Any], after: dict[str, dict[str, Any]], desired: dict[str, dict[str, Any]],
                held: set[str]) -> dict[str, dict[str, Any]]:
    """Declared pour address -> read-back polygon, matched by fingerprint; equal fingerprints pair up in pour order
    (desired order with read-back order). Read-back polygons other state rows hold are never taken."""
    wanted: dict[str, list[str]] = {}
    for operation in plan.get("operations") or []:
        address = operation.get("address")
        source = desired.get(address)
        if operation.get("action") != "delete" and source is not None and source.get("resource_type") == "polygon":
            wanted.setdefault(polygon_fingerprint(source), []).append(address)
    found: dict[str, list[str]] = {}
    for address, resource in after.items():
        if resource.get("resource_type") == "polygon" and address not in held:
            found.setdefault(polygon_fingerprint(resource), []).append(address)
    want_order, found_order = _pour_order(desired), _pour_order(after)
    bound: dict[str, dict[str, Any]] = {}
    for fingerprint, addresses in wanted.items():
        mine = sorted(addresses, key=lambda a: (want_order.get(a, len(want_order)), a))
        theirs = sorted(found.get(fingerprint, []), key=lambda a: (found_order.get(a, len(found_order)), a))
        bound.update({a: after[b] for a, b in zip(mine, theirs)})
    return bound


def imported(state: dict[str, Any], observed: dict[str, dict[str, Any]], addresses: list[str]) -> dict[str, Any]:
    """`state_import`: the state with a managed row for each marker-owned address (no native change)."""
    result = deepcopy(state)
    rows = {row["address"]: row for row in result["resources"]}
    for address in addresses:
        rows[address] = _row(observed[address])
    result["resources"] = sorted(rows.values(), key=lambda row: row["address"])
    result["serial"] = state.get("serial", 0) + 1
    return result


def after_apply(state: dict[str, Any], plan: dict[str, Any], after: dict[str, dict[str, Any]],
                desired: dict[str, dict[str, Any]] | None = None,
                before: dict[str, dict[str, Any]] | None = None) -> dict[str, Any]:
    """The state after an apply (after_apply_counted without the count)."""
    return after_apply_counted(state, plan, after, desired, before)[0]


def after_apply_counted(state: dict[str, Any], plan: dict[str, Any], after: dict[str, dict[str, Any]],
                        desired: dict[str, dict[str, Any]] | None = None,
                        before: dict[str, dict[str, Any]] | None = None) -> tuple[dict[str, Any], int]:
    """The state after an apply and its rekeyed_rows count: every applied operation of a state-backed kind gets a managed row from the
    read-back resource (native id and name as found after save/reopen); plan imports are written too.
    With the desired index, a pour (polygon) binds its read-back by fingerprint, never by name or address (POUR-WRITE1E).
    With the pre-apply observed index (``before``), a pour operation on an observed polygon writes or drops the state
    row that polygon was bound to (bind_polygons), so an update refreshes the row's fingerprint in place and a removal
    drops it (POUR-WRITE1G). Whenever the state is written, every row still keyed by a legacy raw-outline fingerprint
    is re-keyed to the grid one (rekey_legacy_rows against the read-back, POURCONV3); the count is returned."""
    result = deepcopy(state)
    rows = {row["address"]: row for row in result["resources"]}
    target = bind_polygons(before, rows) if before is not None else {}
    changed = False
    pours = None
    if desired is not None:
        planned = {target.get(op.get("address"), op.get("address")) for op in plan.get("operations") or []}
        held = {a: r for a, r in rows.items() if r.get("resource_type") == "polygon" and a not in planned}
        pours = _bind_pours(plan, after, desired, set(bind_polygons(after, held)))
    for operation in plan.get("operations") or []:
        address = operation.get("address")
        resource = after.get(address)
        row_address = target.get(address, address)
        if pours is not None and (desired.get(address) or {}).get("resource_type") == "polygon" and operation.get("action") != "delete":
            if address in pours:
                rows[row_address] = _row(pours[address], row_address)
                changed = True
            continue
        if operation.get("action") == "delete" and resource is None and row_address in rows:
            del rows[row_address]  # an owned resource the apply removed leaves the state with it
            changed = True
            continue
        if resource is None or resource.get("resource_type") not in STATE_BACKED:
            continue
        rows[address] = _row(resource)
        changed = True
    for address in (plan.get("state") or {}).get("imported_in_memory") or []:
        if address in after and address not in rows:
            rows[address] = _row(after[address])
            changed = True
    rekeyed = 0
    if changed:
        rekeyed = rekey_legacy_rows(rows, after)
        result["resources"] = sorted(rows.values(), key=lambda row: row["address"])
        result["serial"] = state.get("serial", 0) + 1
    return result, rekeyed


def moved(state: dict[str, Any], moves: list[dict[str, str]]) -> dict[str, Any]:
    """The state with each row at ``from`` re-addressed to ``to`` (POUR-MOVED1): fingerprint, native id, name and
    last applied hash kept; serial + 1 when a row moved. A missing ``from`` row with ``to`` present is a no-op;
    neither present is POUR_MOVED_UNKNOWN, both present POUR_MOVED_CONFLICT."""
    result = deepcopy(state)
    rows = {row["address"]: row for row in result["resources"]}
    changed = False
    for move in moves:
        old, new = move["from"], move["to"]
        if old in rows and new in rows:
            raise ValueError(f"POUR_MOVED_CONFLICT: the state has rows at both {old} and {new}")
        if old not in rows:
            if new in rows:
                continue
            raise ValueError(f"POUR_MOVED_UNKNOWN: the state has no row at {old}")
        rows[new] = {**rows.pop(old), "address": new}
        changed = True
    if changed:
        result["resources"] = sorted(rows.values(), key=lambda row: row["address"])
        result["serial"] = state.get("serial", 0) + 1
    return result


def owned(state: dict[str, Any] | None, resource_type: str) -> set[str]:
    """Addresses of the managed rows of one state-backed kind (the resources an apply may remove)."""
    return {row["address"] for row in (state or {}).get("resources", []) if row.get("resource_type") == resource_type}


def rows(state: dict[str, Any] | None, resource_type: str) -> dict[str, dict[str, Any]]:
    """The managed rows of one state-backed kind by address (the input of bind_polygons)."""
    return {row["address"]: row for row in (state or {}).get("resources", []) if row.get("resource_type") == resource_type}


def board_rule_address(pcb: str, name: str) -> str:
    """A board rule row's address: the PcbDoc file name (base name only, lower case; one state file per project,
    so two PcbDocs of one name in different folders share rows) plus the rule name, which Altium keeps unique per
    board (case-insensitively). Never a designator."""
    return f"{BOARD_RULE}/{pcb.lower()}/{name}"


def board_rule_fingerprint(rule: dict[str, Any]) -> str:
    """A board rule's identity beside its name: kind + both scopes as written (AUTH2)."""
    return qualified_hash({"kind": rule.get("kind"), "scope1": rule.get("scope1", "All"), "scope2": rule.get("scope2", "All")})


def board_rule_row(pcb: str, rule: dict[str, Any]) -> dict[str, Any]:
    """The row etch records for a board rule it created (C# twin ProjectStateCore.BoardRuleRow)."""
    return {"address": board_rule_address(pcb, rule["name"]), "resource_type": BOARD_RULE, "ownership": "managed",
            "native_id": None, "name": rule["name"], "kind": rule.get("kind"), "pcb": pcb.lower(),
            "fingerprint": board_rule_fingerprint(rule)}


def board_rules(state: dict[str, Any] | None, pcb: str) -> dict[str, dict[str, Any]]:
    """Rule name -> row of the board rules etch created on this PcbDoc."""
    return {row["name"]: row for row in (state or {}).get("resources", [])
            if row.get("resource_type") == BOARD_RULE and row.get("pcb") == pcb.lower()}


def with_board_rules(state: dict[str, Any], pcb: str, created: list[dict[str, Any]], removed: list[str]) -> dict[str, Any]:
    """The state after `etch board apply` wrote rules: a row for each rule etch created, the row of each removed rule
    dropped; serial + 1 when a row changed (C# twin ProjectStateCore.WithBoardRules)."""
    result = deepcopy(state)
    rows = {row["address"]: row for row in result["resources"]}
    before = deepcopy(rows)
    for name in removed:
        rows.pop(board_rule_address(pcb, name), None)
    for rule in created:
        row = board_rule_row(pcb, rule)
        rows[row["address"]] = row
    if rows != before:
        result["resources"] = sorted(rows.values(), key=lambda row: row["address"])
        result["serial"] = state.get("serial", 0) + 1
    return result
