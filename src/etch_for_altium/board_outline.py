"""Board outline read-back -> ordered ``segments_nm`` for ``pcb.board_shape.apply``.

PCB read-backs (``board_outline`` in pcb inspections and design state) list the
outline's straight edges and arcs in two separate arrays, so the segment order
is not visible there. pcb.inspect also returns ``board_outline_segments_nm`` in
Altium's own order; ``outline_segments`` uses it. ``segments_from_readback`` (the
fallback for read-backs without it) chains the lists back into one ordered,
closed outline in the form ``pcb.board_shape.apply`` accepts, so an outline can
be pulled, edited (for example one straight corner chamfered) and applied with
every fillet kept.
"""
from __future__ import annotations

import math
from decimal import ROUND_HALF_UP, Decimal
from typing import Any

# One native coordinate is 1/10000 mil = 2.54 nm.
_NM_PER_INTERNAL = Decimal("2.54")


class OutlineChainError(ValueError):
    """The read-back edges do not form one closed outline."""


def internal_to_nm(value: int) -> int:
    return int((Decimal(int(value)) * _NM_PER_INTERNAL).to_integral_value(rounding=ROUND_HALF_UP))


def deg_to_udeg(value: float) -> int:
    return int((Decimal(repr(float(value))) * 1_000_000).to_integral_value(rounding=ROUND_HALF_UP))


def _arc_far_end(arc: dict[str, Any]) -> tuple[float, float]:
    """The arc end point that is not its vertex (internal units)."""
    cx, cy, r = arc["center_x_internal"], arc["center_y_internal"], arc["radius_internal"]
    vx, vy = arc["vertex_x_internal"], arc["vertex_y_internal"]
    ends = [(cx + r * math.cos(math.radians(a)), cy + r * math.sin(math.radians(a)))
            for a in (arc["start_angle_deg"], arc["end_angle_deg"])]
    return max(ends, key=lambda p: math.hypot(p[0] - vx, p[1] - vy))


def segments_from_readback(board_outline: dict[str, Any], *, snap_internal: int = 400) -> list[dict[str, Any]]:
    """Order a ``board_outline`` read-back (tracks + arcs) into ``segments_nm``.

    A track ends exactly at the next segment's vertex; an arc ends at its far end
    point, matched to the nearest unused vertex within ``snap_internal`` (about
    1 um). Raises ``OutlineChainError`` if the edges do not close into one loop.
    """
    items: list[tuple[tuple[int, int], dict[str, Any]]] = []
    for track in board_outline.get("tracks") or []:
        items.append(((track["x1_internal"], track["y1_internal"]), {"kind": "line", "row": track}))
    for arc in board_outline.get("arcs") or []:
        items.append(((arc["vertex_x_internal"], arc["vertex_y_internal"]), {"kind": "arc", "row": arc}))
    if len(items) < 2:
        raise OutlineChainError("outline has fewer than two segments")
    starts: dict[tuple[int, int], int] = {}
    for index, (start, _) in enumerate(items):
        if start in starts:
            raise OutlineChainError(f"two segments start at {start}")
        starts[start] = index

    def next_index(index: int) -> int:
        start, item = items[index]
        row = item["row"]
        if item["kind"] == "line":
            end = (row["x2_internal"], row["y2_internal"])
            if end not in starts:
                raise OutlineChainError(f"edge from {start} ends at {end}, where no segment starts")
            return starts[end]
        fx, fy = _arc_far_end(row)
        best = min((i for i in range(len(items)) if i != index or len(items) == 1),
                   key=lambda i: math.hypot(items[i][0][0] - fx, items[i][0][1] - fy))
        if math.hypot(items[best][0][0] - fx, items[best][0][1] - fy) > snap_internal:
            raise OutlineChainError(f"arc from {start} ends at ({fx:.0f}, {fy:.0f}), where no segment starts")
        return best

    order, seen, index = [], set(), 0
    while index not in seen:
        seen.add(index)
        order.append(index)
        index = next_index(index)
    if index != 0 or len(order) != len(items):
        raise OutlineChainError(f"outline is not one closed loop ({len(order)} of {len(items)} segments chained)")
    segments = []
    for index in order:
        (vx, vy), item = items[index]
        segment: dict[str, Any] = {"kind": item["kind"], "vertex_nm": [internal_to_nm(vx), internal_to_nm(vy)]}
        if item["kind"] == "arc":
            row = item["row"]
            segment.update({
                "center_nm": [internal_to_nm(row["center_x_internal"]), internal_to_nm(row["center_y_internal"])],
                "radius_nm": internal_to_nm(row["radius_internal"]),
                "start_angle_udeg": deg_to_udeg(row["start_angle_deg"]),
                "end_angle_udeg": deg_to_udeg(row["end_angle_deg"]),
            })
        segments.append(segment)
    return segments


def outline_segments(snapshot: dict[str, Any]) -> list[dict[str, Any]]:
    """Ordered ``segments_nm`` of a pcb inspection, as ``pcb.board_shape.apply`` takes them.

    Prefers ``board_outline_segments_nm``: Altium's own segment order, read
    as is (a self-touching spike or a 1-unit arc end gap stays exactly as
    read, so a pull/apply round trip is a no-op). Read-backs without native
    order fall back to ``segments_from_readback``, which raises
    ``OutlineChainError`` when the separate track/arc lists do not chain.
    """
    native = snapshot.get("board_outline_segments_nm")
    if native:
        return [{key: list(value) if isinstance(value, list) else value for key, value in row.items()} for row in native]
    return segments_from_readback(snapshot["board_outline"])
