"""Turn a pcb.placement.plan result into component pose edits of a design.pcb.pull bundle.

The edited collections go through the normal design.pcb.plan / design.pcb.apply path (approval, convergence check,
net reanalysis); this module only writes the declared poses and marks the moved components managed.

A declared placement (``<board>.placement.json`` from a compiled Board's ``placement()``, status ``declared``, moves
without ``from``) is bound against the pulled bundle first (:func:`bind_declared`): that fills ``from`` and drops the
parts already at their pose, so a second run after apply has no moves. Positions compare with the planner's tolerance
(:data:`design_plan.HALF_NATIVE_UNIT_NM` per axis): Altium reads a declared 24229999 nm back as 24230000, which
design.pcb.plan already treats as no change; rotations compare exactly (modulo a turn)."""
from __future__ import annotations

from typing import Any

from .design_plan import HALF_NATIVE_UNIT_NM

PLAN_SCHEMA = "org.etch.pcb-placement-plan"
SIDES = ("top", "bottom")
TURN_UDEG = 360_000_000


def _components(collections: dict[str, list[dict[str, Any]]]) -> dict[str, list[dict[str, Any]]]:
    rows: dict[str, list[dict[str, Any]]] = {}
    for row in collections.get("components", []):
        rows.setdefault(row["spec"].get("designator"), []).append(row)
    return rows


def _same_position(a: list[Any], b: list[Any]) -> bool:
    """Two ``at_nm`` points within half a native unit per axis (the planner's tolerance) are the same position."""
    return len(a) == len(b) == 2 and all(abs(int(p) - int(q)) <= HALF_NATIVE_UNIT_NM for p, q in zip(a, b))


def bind_declared(collections: dict[str, list[dict[str, Any]]], declared: dict[str, Any]) -> dict[str, Any]:
    """A declared placement -> a planned placement result for :func:`apply_placement_moves` (``collections`` is
    only read). Each move gets ``from`` = the pulled pose (at, rotation, side) and ``to.side``; a part already at its
    declared pose (position within :data:`HALF_NATIVE_UNIT_NM` per axis, rotation compared modulo a turn) is dropped,
    and no moves left is status ``no-change``. Refuses a foreign or non-declared document, a designator twice, a side
    other than top/bottom and a designator missing from (or ambiguous in) the pulled bundle."""
    if declared.get("schema") != PLAN_SCHEMA:
        raise ValueError("not a declared placement (schema org.etch.pcb-placement-plan)")
    if declared.get("status") != "declared":
        raise ValueError(f"placement file status is {declared.get('status')!r}; expected 'declared' (a compiled Board's placement)")
    rows = _components(collections)
    seen: set[str] = set()
    moves = []
    for move in declared.get("moves", []):
        designator = move["designator"]
        if designator in seen:
            raise ValueError(f"component {designator!r} is placed twice in the placement file")
        seen.add(designator)
        side = move.get("side", move["to"].get("side", "top"))
        if side not in SIDES:
            raise ValueError(f"component {designator!r}: side {side!r} is not top or bottom")
        matches = rows.get(designator, [])
        if len(matches) != 1:
            raise ValueError(f"component {designator!r} is {'missing' if not matches else 'ambiguous'} in the pulled board")
        spec = matches[0]["spec"]
        at, rotation = [int(v) for v in move["to"]["at_nm"]], int(move["to"]["rotation_udeg"]) % TURN_UDEG
        here = {"at_nm": list(spec.get("at_nm") or []), "rotation_udeg": spec.get("rotation_udeg"),
                "side": spec.get("side", "top")}
        if (_same_position(here["at_nm"], at) and int(here["rotation_udeg"] or 0) % TURN_UDEG == rotation
                and here["side"] == side):
            continue
        moves.append({"designator": designator, "from": here, "to": {"at_nm": at, "rotation_udeg": rotation, "side": side}})
    return {"schema": PLAN_SCHEMA, "status": "planned" if moves else "no-change", "moves": moves}


def apply_placement_moves(collections: dict[str, list[dict[str, Any]]], plan: dict[str, Any]) -> list[str]:
    """Write each move's ``to`` pose into the component resource with the same designator. Returns the moved
    designators. Refuses a foreign document, an unplanned result, a missing or ambiguous designator and a move whose
    ``from`` pose no longer matches the pulled state (the board changed since the plan; positions within
    :data:`HALF_NATIVE_UNIT_NM`). A ``to.side`` flips the part (design.pcb.apply's component writer handles the layer
    change)."""
    if plan.get("schema") != PLAN_SCHEMA:
        raise ValueError("not a pcb.placement.plan result")
    if plan.get("status") != "planned":
        raise ValueError(f"placement plan status is {plan.get('status')!r}, nothing to apply")
    rows = _components(collections)
    moved = []
    for move in plan.get("moves", []):
        designator = move["designator"]
        matches = rows.get(designator, [])
        if len(matches) != 1:
            raise ValueError(f"component {designator!r} is {'missing' if not matches else 'ambiguous'} in the pulled bundle")
        spec = matches[0]["spec"]
        if (not _same_position(list(spec["at_nm"]), list(move["from"]["at_nm"]))
                or spec["rotation_udeg"] != move["from"]["rotation_udeg"]):
            raise ValueError(f"component {designator!r} moved since the plan; plan again")
        if "side" in move["from"] and spec.get("side", "top") != move["from"]["side"]:
            raise ValueError(f"component {designator!r} changed side since the plan; plan again")
        spec["at_nm"] = list(move["to"]["at_nm"])
        spec["rotation_udeg"] = move["to"]["rotation_udeg"]
        if move["to"].get("side") is not None:
            spec["side"] = move["to"]["side"]
        matches[0]["ownership"] = "managed"
        moved.append(designator)
    return moved
