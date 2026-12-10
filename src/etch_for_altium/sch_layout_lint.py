"""Advisory schematic layout rows (SCH-LINT2B, H185): text over a body, pin, wire or other text; part bodies on
top of each other; designator/comment texts at a manual position.

Input is a ``schematic.inspect`` readback (components with ``designator_text``/``comment_text`` anchors,
justification and autoposition, wires) plus, for part bodies and pins, the placed symbols' library specs (a SchLib
pull bundle: :func:`symbols_from_bundle`). Placement is Altium's: rotate counter-clockwise, then flip X
(SCH-LINT1B). Every row is ADVISORY: it never changes a lint status, an exit code, a save or an apply, and it
carries a fix hint (H182). Coordinates are Altium internal units (1 mil = 10 000); rows report mil.

Text extents are an APPROXIMATION, not Altium's font metrics: width = characters x the drawing profile's
``symbol.body.char_width_mil`` (65 mil at the 10 pt default), height = font size in pt x 10 mil (100 mil at
10 pt), anchored at the readback location by its justification. ``etch lint --svg`` keeps the exact painted
text checks.
"""
from __future__ import annotations

import math
from typing import Any

from . import symbol_style
from .design.schematic import _DIRS, _sym_point, _xform, length, to_tcoord
from .drawing_profile import DrawingProfile

MIL = 10_000
GRID_MIL = 100
Box = tuple[int, int, int, int]
_TEXTS = (("designator_text", "designator"), ("comment_text", "comment"))


def symbols_from_bundle(bundle: dict) -> dict[str, dict]:
    """SchLib pull/desired bundle -> {symbol name: spec} (the specs :func:`place` reads)."""
    return {str(r["name"]): r.get("spec") or {} for r in bundle.get("resources") or []
            if isinstance(r, dict) and r.get("kind") == "symbol" and r.get("name")}


def _orientation(value: Any) -> int:
    text = str(value if value is not None else 0).split()[0]
    return int(text) % 360 if text.lstrip("-").isdigit() and int(text) % 90 == 0 else 0


def place(spec: dict, at: tuple[int, int], rot: int, mirror: bool) -> tuple[Box | None, dict[str, tuple[tuple[int, int], tuple[int, int]]]]:
    """Body box and pins {designator: (anchor, electrical end)} of a symbol placed at ``at`` (internal units)."""
    ox, oy = at
    rot = int(rot or 0) % 360

    def put(p: tuple[int, int]) -> tuple[int, int]:
        x, y = _xform(p[0], p[1], rot, bool(mirror))
        return ox + to_tcoord(x), oy + to_tcoord(y)

    xs: list[int] = []
    ys: list[int] = []
    pins: dict[str, tuple[tuple[int, int], tuple[int, int]]] = {}
    for i, prim in enumerate(spec.get("primitives") or []):
        kind, what = prim.get("kind"), f"symbol primitive {i}"
        if kind == "pin":
            px, py = _sym_point(prim["at"], what)
            ln = length(prim.get("length", "0mil"), what).nm
            dx, dy = _DIRS[_orientation(prim.get("orientation"))]
            pins[str(prim.get("designator"))] = (put((px, py)), put((px + dx * ln, py + dy * ln)))
        elif kind in ("rectangle", "line", "polyline"):
            points = prim.get("vertices") if kind == "polyline" else [prim.get("at"), prim.get("corner")]
            for point in points or []:
                if point is not None:
                    x, y = put(_sym_point(point, what))
                    xs.append(x)
                    ys.append(y)
    return ((min(xs), min(ys), max(xs), max(ys)) if xs else None), pins


def _overlap(a: Box, b: Box) -> int:
    """Smallest move (internal units) that separates two boxes; 0 when they only touch or are apart."""
    if a[0] < b[2] and b[0] < a[2] and a[1] < b[3] and b[1] < a[3]:
        return min(a[2] - b[0], b[2] - a[0], a[3] - b[1], b[3] - a[1])
    if a[0] == a[2] and b[0] < a[0] < b[2] and a[1] < b[3] and b[1] < a[3]:  # vertical segment
        return min(a[0] - b[0], b[2] - a[0])
    if a[1] == a[3] and b[1] < a[1] < b[3] and a[0] < b[2] and b[0] < a[2]:  # horizontal segment
        return min(a[1] - b[1], b[3] - a[1])
    return 0


def _segment(a: tuple[int, int], b: tuple[int, int]) -> Box:
    return min(a[0], b[0]), min(a[1], b[1]), max(a[0], b[0]), max(a[1], b[1])


def _mil_up(internal: int) -> int:
    """A move in mil, rounded up to the 100 mil grid."""
    return max(GRID_MIL, math.ceil(internal / MIL / GRID_MIL) * GRID_MIL)


def _where(a: Box, b: Box) -> dict[str, float]:
    x0, y0 = max(a[0], b[0]), max(a[1], b[1])
    return {"x_mil": x0 / MIL, "y_mil": y0 / MIL}


def text_box(text: str, detail: dict, *, char_mil: int, height_mil: int) -> Box | None:
    """Approximate extent of an attached text from its readback anchor, rotation and justification."""
    at = detail.get("at_internal")
    if not text or not isinstance(at, (list, tuple)) or len(at) != 2:
        return None
    w, h = len(text) * char_mil * MIL, height_mil * MIL
    if int(detail.get("rotation") or 0) % 180:
        w, h = h, w
    j = int(detail.get("justification") or 0)
    x0 = int(at[0]) - (j % 3) * w // 2
    y0 = int(at[1]) - (j // 3) * h // 2
    return x0, y0, x0 + w, y0 + h


def advisory(primitives: list[dict], symbols: dict[str, dict] | None = None, *, sheet: str = "",
             profile: DrawingProfile | None = None) -> list[dict]:
    """Advisory layout rows for one sheet readback; never raises on a part it cannot place (it is skipped)."""
    r = symbol_style.rules(profile)
    char_mil, height_mil = int(r.char_mil), int(r.font_size) * 10
    symbols = symbols or {}
    rows: list[dict] = []

    def row(kind: str, designators: list[str], where: dict, fix: str, message: str) -> None:
        rows.append({"kind": kind, "severity": "advisory", "sheet": sheet, "designators": designators,
                     "location": where, "message": message, "fix": fix})

    parts: list[tuple[str, Box | None, dict]] = []
    texts: list[tuple[str, str, str, Box, bool | None]] = []  # owner, field, text, box, autoposition
    wires: list[Box] = []
    for item in primitives:
        spec = item.get("specific") or {}
        kind = spec.get("kind") or item.get("kind")
        if kind in ("wire", "bus"):
            pts = [(int(v["x"]), int(v["y"])) for v in spec.get("vertices") or [] if isinstance(v, dict)]
            wires += [_segment(a, b) for a, b in zip(pts, pts[1:])]
            continue
        if kind != "component":
            continue
        des = str(spec.get("designator") or item.get("unique_id") or "?")
        loc = item.get("location") or {}
        body, pins = None, {}
        bounds = spec.get("body_bounds")
        if isinstance(bounds, dict) and {"x1", "y1", "x2", "y2"} <= set(bounds):
            body = (min(bounds["x1"], bounds["x2"]), min(bounds["y1"], bounds["y2"]),
                    max(bounds["x1"], bounds["x2"]), max(bounds["y1"], bounds["y2"]))
        sym = symbols.get(str(spec.get("lib_reference") or ""))
        if sym is not None and "x" in loc and "y" in loc:
            try:
                placed, pins = place(sym, (int(loc["x"]), int(loc["y"])), int(spec.get("rotation") or 0),
                                     bool(spec.get("mirrored")))
                body = body or placed
            except Exception:  # noqa: BLE001 - advisory: an unreadable symbol only loses its geometry rows
                pins = {}
        parts.append((des, body, pins))
        for field, name in _TEXTS:
            detail = spec.get(field)
            if not isinstance(detail, dict) or detail.get("visible") is False:
                continue
            box = text_box(str(spec.get(name) or ""), detail, char_mil=char_mil, height_mil=height_mil)
            if box is not None:
                texts.append((des, field, str(spec.get(name)), box, detail.get("autoposition")))
            if detail.get("autoposition") is False:
                at = detail.get("at_internal") or [0, 0]
                row("manual-position", [des], {"x_mil": int(at[0]) / MIL, "y_mil": int(at[1]) / MIL},
                    f"drop {field} offset_internal to let Altium autoposition (schematic.apply without {field})",
                    f"{des} {name} '{spec.get(name)}' is at a manual position (autoposition off)")

    def text_fix(owner: str, field: str, auto: bool | None, n: int) -> str:
        if auto is False:
            return f"move {field} of {owner} by >= {n} mil, or drop its offset_internal to let Altium autoposition"
        return f"move part {owner} by >= {n} mil (Altium re-places its autopositioned text), or set {field} offset_internal"

    for i, (owner, field, text, box, auto) in enumerate(texts):
        for des, body, pins in parts:
            if body is not None and (d := _overlap(box, body)):
                row("text-over-body", [owner, des], _where(box, body), text_fix(owner, field, auto, _mil_up(d)),
                    f"{owner} '{text}' overlaps the body of {des}")
            for pin, (anchor, end) in sorted(pins.items()):
                seg = _segment(anchor, end)
                if d := _overlap(seg, box):
                    row("text-over-pin", [owner, des], _where(box, seg), text_fix(owner, field, auto, _mil_up(d)),
                        f"{owner} '{text}' overlaps pin {pin} of {des}")
        for seg in wires:
            if d := _overlap(seg, box):
                row("text-over-wire", [owner], _where(box, seg), text_fix(owner, field, auto, _mil_up(d)),
                    f"{owner} '{text}' is crossed by a wire")
                break
        for other, ofield, otext, obox, oauto in texts[i + 1:]:
            if d := _overlap(box, obox):
                row("text-over-text", [owner, other], _where(box, obox), text_fix(other, ofield, oauto, _mil_up(d)),
                    f"{owner} '{text}' overlaps {other} '{otext}'")
    for i, (des, body, _) in enumerate(parts):
        for other, obody, _ in parts[i + 1:]:
            if body is not None and obody is not None and (d := _overlap(body, obody)):
                row("body-overlap", [des, other], _where(body, obody), f"move part {other} by >= {_mil_up(d)} mil",
                    f"the bodies of {des} and {other} overlap")
    return rows
