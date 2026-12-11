"""Offline accordion (meander) generator for single-ended length tuning (experimental).

Builds the track list Altium stores in a NetLengthTuning union (``IPCB_Accordion2`` ACCLIST) for a straight seed
segment, from the pattern settings and one signed height per turn. Coordinates are Altium internal units
(1 = 0.0001 mil = 2.54 nm).

Geometry model (fitted to native samples, see ``fixtures/tuning/accordion-native-samples.json``):

- ``pitch = gap + width`` (leg centre spacing), ``m = mitre_ratio * pitch`` (45-degree chamfer size).
- Leg ``k`` stands at ``u_k = pitch / 2 + k * pitch`` along the seed from its start. Turn ``j`` runs between legs
  ``j`` and ``j + 1`` at signed height ``h_j`` (positive = left of the start->end direction, 0 = on the seed).
  The lead-in before leg 0 and the lead-out after the last leg lie on the seed (height 0).
- Each corner is a 45-degree chamfer. A turn at height ``h != 0`` takes ``c = min(m, |h|)``; a corner on the
  seed takes ``min(m, |leg| - c_other)`` and, at the ends, no more than the room left to the seed end.
- A leg that crosses the seed is split there into two tracks. Where two height-0 turns meet, the seed run is
  split at the leg position. Collinear pieces inside one run are merged.

What is not modelled yet: how Altium picks the heights (target length, clip, amplitude limit, tuning area) and
the order and direction of the ACCLIST entries. ``solve_single_height`` covers the one-turn case against
``accordion_length`` (sum of per-track lengths, each rounded half up).
"""

from __future__ import annotations

import math
from dataclasses import dataclass
from typing import Sequence

Track = tuple[int, int, int, int, int]
_INCREMENTAL = False  # experiment: per-piece incremental rounding matched worse (58 vs 24 differing tracks)


@dataclass(frozen=True)
class AccordionSpec:
    start: tuple[int, int]
    end: tuple[int, int]
    width: int
    gap: int
    heights: tuple[int, ...]
    mitre_ratio: float = 0.25


def _round(value: float) -> int:
    return math.floor(value + 0.5)


def _sign(value: float) -> int:
    return (value > 0) - (value < 0)


def _local_polyline(spec: AccordionSpec) -> list[list[tuple[float, float]]]:
    """Runs of (u, v) points; each run is one straight piece chain, split where Altium splits tracks."""
    sx, sy = spec.start
    ex, ey = spec.end
    length = math.hypot(ex - sx, ey - sy)
    pitch = spec.gap + spec.width
    m = float(_round(spec.mitre_ratio * pitch))
    turns = [0.0, *[float(h) for h in spec.heights], 0.0]
    pieces: list[tuple[tuple[float, float], tuple[float, float]]] = []
    cursor = (0.0, 0.0)
    for k in range(len(spec.heights) + 1):
        a, b = turns[k], turns[k + 1]
        u = pitch / 2 + k * pitch
        if a == b:
            if a == 0:
                pieces.append((cursor, (u, 0.0)))
                cursor = (u, 0.0)
            continue
        delta = abs(b - a)
        ca = min(m, abs(a)) if a else None
        cb = min(m, abs(b)) if b else None
        if ca is None:
            ca = max(0.0, min(m, delta - cb, u))
        if cb is None:
            room = length - u if k == len(spec.heights) else m
            cb = max(0.0, min(m, delta - ca, room))
        s = _sign(b - a)
        p1, p2 = (u - ca, a), (u, a + s * ca)
        p3, p4 = (u, b - s * cb), (u + cb, b)
        if p1 != cursor:
            pieces.append((cursor, p1))
        if p2 != p1:
            pieces.append((p1, p2))
        if p3 != p2:
            if a * b < 0 and _sign(p2[1]) * _sign(p3[1]) < 0:
                pieces.append((p2, (u, 0.0)))
                pieces.append(((u, 0.0), p3))
            else:
                pieces.append((p2, p3))
        if p4 != p3:
            pieces.append((p3, p4))
        cursor = p4
    if cursor[0] < length:
        pieces.append((cursor, (length, 0.0)))
    return [list(p) for p in pieces]


def accordion_tracks(spec: AccordionSpec) -> list[Track]:
    """ACCLIST tracks (x1, y1, x2, y2, width) in walk order from start to end."""
    sx, sy = spec.start
    ex, ey = spec.end
    length = math.hypot(ex - sx, ey - sy)
    ux, uy = (ex - sx) / length, (ey - sy) / length
    nx, ny = -uy, ux

    def world(p: tuple[float, float]) -> tuple[int, int]:
        return _round(sx + p[0] * ux + p[1] * nx), _round(sy + p[0] * uy + p[1] * ny)

    if _INCREMENTAL:
        def world(p: tuple[float, float], _c: dict = {}) -> tuple[int, int]:  # noqa: B006
            key = p
            if key not in _c:
                _c[key] = (_round(sx + p[0] * ux + p[1] * nx), _round(sy + p[0] * uy + p[1] * ny))
            return _c[key]
    out: list[Track] = []
    prev_local, prev_world = (0.0, 0.0), (sx, sy)
    for (p, q) in _local_polyline(spec):
        if _INCREMENTAL:
            a = prev_world if p == prev_local else world(p)
            du, dv = q[0] - p[0], q[1] - p[1]
            b = (a[0] + _round(du * ux + dv * nx), a[1] + _round(du * uy + dv * ny))
            prev_local, prev_world = q, b
        else:
            a, b = world(p), world(q)
        if a != b:
            out.append((a[0], a[1], b[0], b[1], spec.width))
    return out


def track_length(tracks: Sequence[Track]) -> float:
    return sum(math.hypot(t[2] - t[0], t[3] - t[1]) for t in tracks)


def accordion_length(tracks: Sequence[Track]) -> int:
    """Length Altium reports for a tuning union (``AccordionLength``): the sum of the per-track lengths, each rounded
    half up to an integer unit. Matches all native samples exactly; the float sum is off by up to 4 units."""
    return sum(_round(math.hypot(t[2] - t[0], t[3] - t[1])) for t in tracks)


def solve_single_height(spec: AccordionSpec, accordion_length_target: int, sign: int = 1) -> int:
    """Height of a one-turn accordion whose ``accordion_length`` equals the target (smallest such height).

    Bisection on the integer height, then the closest height (ties -> smaller). Raises ``ValueError`` when the target
    is out of reach.
    """

    def length(h: int) -> int:
        return accordion_length(accordion_tracks(_with(spec, sign * h)))

    lo, hi = 0, 1
    while length(hi) < accordion_length_target:
        hi *= 2
        if hi > 10**10:
            raise ValueError("accordion length out of reach")
    while hi - lo > 1:
        mid = (lo + hi) // 2
        if length(mid) < accordion_length_target:
            lo = mid
        else:
            hi = mid
    best = min((lo, hi), key=lambda h: (abs(length(h) - accordion_length_target), h))
    return sign * best


def _with(spec: AccordionSpec, height: int) -> AccordionSpec:
    return AccordionSpec(spec.start, spec.end, spec.width, spec.gap, (height,), spec.mitre_ratio)
