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
#: Sanity limit for the range check without an outline (BOARDFIX1): |x| and |y| of a part origin at most 100 in, the
#: side of Altium's workspace. Symmetric around 0 because the frame of ``at_nm`` may be offset from the workspace corner.
MAX_EXTENT_NM = 2_540_000_000
OUTLINE_ADDRESS = "pcb/board-geometry/main"


#: The pull files a resource under its ``resource_type`` + "s" (pcb_mirror.project, PcbMirrorCodec.Collection).
OUTLINE_COLLECTION = "board-geometrys"
#: Warning code when the pulled bundle has no readable outline: the off-board check is skipped, visibly (BOARDFIX6).
OUTLINE_UNAVAILABLE = "BOARD_OUTLINE_UNAVAILABLE"


def board_outline(collections: dict[str, list[dict[str, Any]]]) -> list[dict[str, Any]] | None:
    """The pulled board outline (``vertex_nm`` segments of ``pcb/board-geometry/main``), or None when not known.

    BOARDFIX6: the row lives in the collection :data:`OUTLINE_COLLECTION`; up to BOARDFIX5 only ``resources`` was
    read, so a live pull never had an outline. Any other collection is searched too (address is the identity)."""
    names = [OUTLINE_COLLECTION] + sorted(name for name in collections if name != OUTLINE_COLLECTION)
    for row in (row for name in names for row in collections.get(name) or []):
        if isinstance(row, dict) and row.get("address") == OUTLINE_ADDRESS:
            outline = (row.get("spec") or {}).get("outline")
            if isinstance(outline, list) and len(outline) >= 3 and all(isinstance(s, dict) and s.get("vertex_nm") for s in outline):
                return outline
    return None


def _on_board(outline: list[dict[str, Any]], x: int, y: int) -> bool:
    """Inside or on the outline. A straight-edged outline is tested as its polygon; one with arcs by its bounding box
    with each arc's full circle (never refuses a part inside an arc bulge)."""
    points = [(int(s["vertex_nm"][0]), int(s["vertex_nm"][1])) for s in outline]
    if any(s.get("kind") != "line" for s in outline):
        xs, ys = [p[0] for p in points], [p[1] for p in points]
        for s in outline:
            if s.get("center_nm") and s.get("radius_nm") is not None:
                cx, cy, r = int(s["center_nm"][0]), int(s["center_nm"][1]), int(s["radius_nm"])
                xs += [cx - r, cx + r]
                ys += [cy - r, cy + r]
        return min(xs) <= x <= max(xs) and min(ys) <= y <= max(ys)
    inside = False
    for (x1, y1), (x2, y2) in zip(points, points[1:] + points[:1]):
        if (x2 - x1) * (y - y1) == (y2 - y1) * (x - x1) and min(x1, x2) <= x <= max(x1, x2) and min(y1, y2) <= y <= max(y1, y2):
            return True
        if (y1 > y) != (y2 > y) and x < x1 + (y - y1) * (x2 - x1) / (y2 - y1):
            inside = not inside
    return inside


def check_on_board(collections: dict[str, list[dict[str, Any]]], moves: list[dict[str, Any]]) -> list[str]:
    """Refuse moves whose part origin ends outside the pulled board outline (BOARD_PLACE_OFF_BOARD), or, with no
    outline known, beyond Altium's workspace (BOARD_PLACE_OUT_OF_RANGE). Runs before plan and apply (AUTH1LIVE).
    Returns the warnings for the reply: with moves but no readable outline, one :data:`OUTLINE_UNAVAILABLE` (the
    off-board check was skipped; never a quiet skip, BOARDFIX6)."""
    outline = board_outline(collections)
    for move in moves:
        x, y = (int(v) for v in move["to"]["at_nm"])
        if outline is None and max(abs(x), abs(y)) > MAX_EXTENT_NM:
            raise ValueError(f"BOARD_PLACE_OUT_OF_RANGE: component {move['designator']!r} at_nm [{x}, {y}] is beyond the "
                             f"100 in sanity limit (|x|, |y| <= {MAX_EXTENT_NM} nm); fix the placement")
        if outline is not None and not _on_board(outline, x, y):
            raise ValueError(f"BOARD_PLACE_OFF_BOARD: component {move['designator']!r} at_nm [{x}, {y}] is outside the "
                             "board outline; fix the placement")
    if outline is None and moves:
        return [f"{OUTLINE_UNAVAILABLE}: the pulled bundle has no readable board outline ({OUTLINE_ADDRESS}); the "
                "off-board check was skipped (only the 100 in range check ran)"]
    return []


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
