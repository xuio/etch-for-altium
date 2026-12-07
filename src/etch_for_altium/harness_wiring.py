"""Plan Harness Design wiring diagram content from the boards' signal-harness definitions.

``harness.inspect`` reads each board project's harness definitions (harness id plus entry names); the sheets' harness
connectors (``schematic.inspect``) give the same pairs before Altium has written a definition file. Two boards that
carry the same harness id are joined by a cable: one harness connector per board, one pin per entry, and one wire
per entry name the boards share. The result is the parameter object for the ``harness.wiring.apply`` action
(without ``path`` and ``expected_sha256``, which the caller binds to the inspected WirDoc).
"""
from __future__ import annotations

import re
from typing import Any, Iterable, Mapping

MIL = 10_000                 # Altium schematic internal units per mil
PITCH = 200 * MIL            # pin pitch: room for the pin numbers and the wire labels
CONNECTOR_GAP = 5000 * MIL   # horizontal distance between the two connector body edges
ROW_GAP = 400 * MIL          # vertical gap between cables
ORIGIN = (3000 * MIL, 6000 * MIL)   # top of the first cable, inside an A4 landscape sheet
_ID = re.compile(r"[^A-Za-z0-9_-]+")

def _safe_id(text: str, limit: int = 32) -> str:
    value = _ID.sub("_", text).strip("_") or "X"
    return value[:limit]


def _definitions(inspection: Mapping[str, Any] | Iterable[Mapping[str, Any]]) -> dict[str, list[str]]:
    """Harness id -> sorted entry names, from ``harness.inspect`` (project harness definitions) or from the sheets'
    harness connectors (``schematic.inspect`` results with ``include_primitives``; the connector type is the id).
    A project whose harness definition file has not been generated yet reports no definitions; its sheets still carry
    the connectors."""
    found: dict[str, set[str]] = {}

    def add(harness_id: Any, entries: Iterable[Any]) -> None:
        key = str(harness_id or "").strip()
        names = {str(entry).strip() for entry in entries if str(entry).strip()}
        if key and names:
            found.setdefault(key, set()).update(names)

    sources = [inspection] if isinstance(inspection, Mapping) else list(inspection)
    for source in sources:
        for definition in source.get("definitions") or ():
            add(definition.get("harness_id"), definition.get("entries") or ())
        for primitive in source.get("primitives") or ():
            specific = primitive.get("specific") or {}
            if specific.get("kind") == "harness-connector":
                add(specific.get("name"), (entry.get("name") for entry in specific.get("entries") or ()))
    return {key: sorted(value) for key, value in found.items()}


def plan_from_harnesses(boards: Iterable[Mapping[str, Any]], harness_ids: Iterable[str] | None = None,
                        colors: Iterable[str] | None = None) -> dict[str, Any]:
    """Wiring plan for exactly two boards.

    Each board is ``{"id": str, "designator": str, "inspection": ...}``, where ``inspection`` is a ``harness.inspect``
    result, a ``schematic.inspect`` result (``include_primitives``), or a list of them; ``designator`` is the
    connector designator on the wiring diagram (for example the board's mating connector, ``J1``). Harness ids present on
    both boards become one cable each; ``harness_ids`` limits the selection. Entries present on only one board get a
    pin but no wire and are listed under ``unmatched`` so the caller can see them. ``colors`` (Altium wire colour
    names, cycled in entry order) sets each wire's primary colour; without it Altium's default colour stays.
    """
    palette = tuple(colors or ())
    boards = list(boards)
    if len(boards) != 2:
        raise ValueError("plan_from_harnesses joins exactly two boards")
    (left, right) = boards
    left_defs, right_defs = _definitions(left["inspection"]), _definitions(right["inspection"])
    wanted = set(harness_ids) if harness_ids is not None else None
    shared = sorted(h for h in left_defs.keys() & right_defs.keys() if wanted is None or h in wanted)
    if not shared:
        raise ValueError("the two boards share no harness definition")
    connectors: list[dict[str, Any]] = []
    wires: list[dict[str, Any]] = []
    unmatched: list[dict[str, str]] = []
    top = ORIGIN[1]
    for harness in shared:
        entries = sorted(set(left_defs[harness]) | set(right_defs[harness]))
        pins = [{"designator": str(index + 1), "name": entry} for index, entry in enumerate(entries)]
        suffix = _safe_id(harness, 12)
        ids = {}
        for board, side, x, defs in ((left, "right", ORIGIN[0], left_defs), (right, "left", ORIGIN[0] + CONNECTOR_GAP, right_defs)):
            connector_id = _safe_id(f"{board['id']}_{suffix}")
            ids[board["id"]] = connector_id
            own = set(defs[harness])
            connectors.append({
                "id": connector_id,
                "designator": str(board["designator"]),
                "at_internal": [x, top],
                "side": side,
                "pitch_internal": PITCH,
                "comment": harness,
                "pins": [pin for pin in pins if pin["name"] in own],
            })
            unmatched.extend({"board": board["id"], "harness": harness, "entry": entry}
                             for entry in sorted(set(entries) - set(defs[harness])))
        for index, entry in enumerate(entries):
            if entry not in left_defs[harness] or entry not in right_defs[harness]:
                continue
            pin = str(index + 1)
            wire = {"id": _safe_id(f"W_{suffix}_{pin}"), "from": f"{ids[left['id']]}.{pin}", "to": f"{ids[right['id']]}.{pin}",
                    "designator": f"W{len(wires) + 1}"}
            if palette:
                wire["color_name"] = palette[len(wires) % len(palette)]
            wires.append(wire)
        top -= (len(entries) + 2) * PITCH + ROW_GAP
    return {"connectors": connectors, "wires": wires, "unmatched": unmatched, "harnesses": shared}


def apply_params(plan: Mapping[str, Any], path: str, expected_sha256: str) -> dict[str, Any]:
    """The ``harness.wiring.apply`` parameter object for a plan and an inspected WirDoc."""
    return {"path": path, "expected_sha256": expected_sha256, "connectors": plan["connectors"], "wires": plan["wires"]}
