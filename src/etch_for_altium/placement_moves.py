"""Turn a pcb.placement.plan result into component pose edits of a design.pcb.pull bundle.

The edited collections go through the normal design.pcb.plan / design.pcb.apply path (approval, convergence check,
net reanalysis); this module only writes the declared poses and marks the moved components managed."""
from __future__ import annotations

from typing import Any

PLAN_SCHEMA = "org.etch.pcb-placement-plan"


def apply_placement_moves(collections: dict[str, list[dict[str, Any]]], plan: dict[str, Any]) -> list[str]:
    """Write each move's ``to`` pose into the component resource with the same designator. Returns the moved
    designators. Refuses a foreign document, an unplanned result, a missing or ambiguous designator and a move whose
    ``from`` pose no longer matches the pulled state (the board changed since the plan)."""
    if plan.get("schema") != PLAN_SCHEMA:
        raise ValueError("not a pcb.placement.plan result")
    if plan.get("status") != "planned":
        raise ValueError(f"placement plan status is {plan.get('status')!r}, nothing to apply")
    rows: dict[str, list[dict[str, Any]]] = {}
    for row in collections.get("components", []):
        rows.setdefault(row["spec"]["designator"], []).append(row)
    moved = []
    for move in plan.get("moves", []):
        designator = move["designator"]
        matches = rows.get(designator, [])
        if len(matches) != 1:
            raise ValueError(f"component {designator!r} is {'missing' if not matches else 'ambiguous'} in the pulled bundle")
        spec = matches[0]["spec"]
        if [list(spec["at_nm"]), spec["rotation_udeg"]] != [list(move["from"]["at_nm"]), move["from"]["rotation_udeg"]]:
            raise ValueError(f"component {designator!r} moved since the plan; plan again")
        spec["at_nm"] = list(move["to"]["at_nm"])
        spec["rotation_udeg"] = move["to"]["rotation_udeg"]
        matches[0]["ownership"] = "managed"
        moved.append(designator)
    return moved
