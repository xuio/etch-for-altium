from __future__ import annotations

"""Deterministic, package-aware validation of native PcbLib inspection data.

The validator consumes only properties reported by Altium.  Missing primitive
families produce explicit ``unsupported`` findings; they are never treated as
an empty or valid layer.
"""

from dataclasses import dataclass
import math
import re
from typing import Iterable


@dataclass(frozen=True)
class Box:
    left: float
    bottom: float
    right: float
    top: float

    def expanded(self, value: float) -> "Box":
        return Box(self.left - value, self.bottom - value,
                   self.right + value, self.top + value)

    def overlaps(self, other: "Box") -> bool:
        return not (self.right <= other.left or other.right <= self.left or
                    self.top <= other.bottom or other.top <= self.bottom)

    def contains(self, other: "Box") -> bool:
        return (self.left <= other.left and self.bottom <= other.bottom and
                self.right >= other.right and self.top >= other.top)


def _num(value, default: float = 0.0) -> float:
    return float(value) if isinstance(value, (int, float)) and not isinstance(value, bool) else default


def _xy(item: dict) -> tuple[float, float]:
    if "x_coord" in item:
        return _num(item.get("x_coord")), _num(item.get("y_coord"))
    at = item.get("at_coord") or item.get("at_mil") or [0, 0]
    return _num(at[0]), _num(at[1])


def _pad_box(item: dict) -> Box:
    x, y = _xy(item)
    sx = _num(item.get("x_size_coord", (item.get("size_coord") or item.get("size_mil") or [0, 0])[0]))
    sy = _num(item.get("y_size_coord", (item.get("size_coord") or item.get("size_mil") or [0, 0])[1]))
    angle = math.radians(_num(item.get("rotation", item.get("rotation_deg"))))
    width = abs(sx * math.cos(angle)) + abs(sy * math.sin(angle))
    height = abs(sx * math.sin(angle)) + abs(sy * math.cos(angle))
    return Box(x - width / 2, y - height / 2, x + width / 2, y + height / 2)


def _track_box(item: dict) -> Box:
    width = _num(item.get("width_coord")) / 2
    return Box(min(_num(item.get("x1_coord")), _num(item.get("x2_coord"))) - width,
               min(_num(item.get("y1_coord")), _num(item.get("y2_coord"))) - width,
               max(_num(item.get("x1_coord")), _num(item.get("x2_coord"))) + width,
               max(_num(item.get("y1_coord")), _num(item.get("y2_coord"))) + width)


def _finding(code: str, severity: str = "error", **details) -> dict:
    return {"code": code, "severity": severity, **details}


def classify_package(footprint: dict) -> str:
    name = str(footprint.get("name", "")).upper()
    pads = footprint.get("pads", [])
    if re.search(r"(?:^|[-_])(?:BGA|FBGA|WLCSP)", name): return "bga"
    if "QFN" in name or "DFN" in name: return "qfn"
    if "CAPPRD" in name or "RADIAL" in name: return "radial-polarized"
    if any(_num(p.get("hole_coord", p.get("hole_mil"))) > 0 for p in pads): return "tht"
    if re.search(r"(?:^|[-_])(C|R|L)-(?:0201|0402|0603|0805|1206|1210|2010|2512)", name): return "chip-passive"
    if "CONN" in name or "USB" in name or "DF40" in name or "TRS" in name: return "connector"
    return "generic"


def _duplicates(items: Iterable[dict], key) -> list[str]:
    seen, result = set(), []
    for item in items:
        value = key(item)
        if value in seen: result.append(str(value))
        seen.add(value)
    return sorted(set(result))


def validate_footprint(footprint: dict, policy: dict | None = None) -> dict:
    """Validate one native footprint snapshot without inventing geometry."""
    policy = policy or {}
    package = policy.get("package", classify_package(footprint))
    grid = _num(policy.get("grid_coord", 10_000), 10_000)
    silk_clearance = _num(policy.get("silk_clearance_coord", 0))
    findings: list[dict] = []
    pads = footprint.get("pads", [])
    tracks = footprint.get("tracks", [])
    complete = footprint.get("completeness", footprint.get("inspection", {}))

    if not pads:
        findings.append(_finding("no-pads"))
    duplicate_names = _duplicates(pads, lambda item: str(item.get("designator", item.get("name", ""))))
    if duplicate_names and package not in {"bga"}:
        findings.append(_finding("duplicate-pad-designators", values=duplicate_names))
    for index, pad in enumerate(pads):
        x, y = _xy(pad)
        if grid and (round(x) % round(grid) or round(y) % round(grid)):
            findings.append(_finding("pad-off-grid", "warning", pad=index,
                                     designator=pad.get("designator", pad.get("name")), x=x, y=y,
                                     grid_coord=grid))
        hole = _num(pad.get("hole_coord", pad.get("hole_mil")))
        box = _pad_box(pad)
        if hole and min(box.right - box.left, box.top - box.bottom) <= hole:
            findings.append(_finding("non-positive-annular-ring", pad=index, hole=hole))

    for left in range(len(pads)):
        for right in range(left + 1, len(pads)):
            if _pad_box(pads[left]).overlaps(_pad_box(pads[right])):
                a = str(pads[left].get("designator", pads[left].get("name", "")))
                b = str(pads[right].get("designator", pads[right].get("name", "")))
                if a != b or not policy.get("allow_same_designator_overlap", False):
                    findings.append(_finding("copper-pad-overlap", pads=[a, b]))

    if complete.get("tracks") is False:
        findings.append(_finding("silkscreen-clearance-unverifiable", "unsupported",
                                 reason="track inspection is incomplete"))
    else:
        copper = [_pad_box(pad).expanded(silk_clearance) for pad in pads]
        for index, track in enumerate(tracks):
            if str(track.get("layer", "")).casefold() not in {"top overlay", "bottom overlay"}:
                continue
            if any(_track_box(track).overlaps(box) for box in copper):
                findings.append(_finding("silkscreen-over-pad", track=index, layer=track.get("layer")))

    if complete.get("bodies") is False:
        findings.append(_finding("three-d-model-unverifiable", "unsupported",
                                 reason="component-body inspection is incomplete"))
    elif not footprint.get("bodies") and not policy.get("allow_missing_3d", False):
        findings.append(_finding("missing-three-d-model"))

    if package == "chip-passive":
        if len(pads) != 2:
            findings.append(_finding("chip-passive-pad-count", expected=2, actual=len(pads)))
        if len(pads) == 2:
            a, b = _xy(pads[0]), _xy(pads[1])
            if not (math.isclose(a[0], -b[0], abs_tol=grid / 2) and
                    math.isclose(a[1], -b[1], abs_tol=grid / 2)):
                findings.append(_finding("chip-passive-not-origin-symmetric"))
            for pad in pads:
                shape = str(pad.get("top_shape", pad.get("shape", ""))).casefold()
                if shape not in {"rectangular", "rectangle", "rect"}:
                    findings.append(_finding("chip-passive-pad-not-rectangular",
                                             pad=pad.get("designator", pad.get("name")), shape=shape))
    elif package == "bga":
        names = [str(p.get("designator", p.get("name", ""))).upper() for p in pads]
        invalid = [name for name in names if not re.fullmatch(r"[A-Z]{1,3}[0-9]{1,3}", name)]
        if invalid: findings.append(_finding("bga-invalid-ball-names", values=invalid))
        rotations = {round(_num(p.get("rotation", p.get("rotation_deg"))) % 90, 6) for p in pads}
        if len(rotations) > 1: findings.append(_finding("bga-inconsistent-pad-rotation", values=sorted(rotations)))
    elif package == "qfn":
        if not any(str(p.get("designator", p.get("name", ""))).upper() in {"EP", "DAP", "69"}
                   or (_pad_box(p).left < 0 < _pad_box(p).right and _pad_box(p).bottom < 0 < _pad_box(p).top)
                   for p in pads):
            findings.append(_finding("qfn-exposed-pad-not-found", "warning"))
    elif package in {"tht", "radial-polarized"}:
        for pad in pads:
            if _num(pad.get("hole_coord", pad.get("hole_mil"))) <= 0:
                findings.append(_finding("tht-pad-without-hole", pad=pad.get("designator", pad.get("name"))))
        if package == "radial-polarized" and not any(str(p.get("designator", p.get("name", ""))) in {"1", "+"} for p in pads):
            findings.append(_finding("polarized-pin-one-not-identifiable"))

    unexpected = footprint.get("unexpected_objects", [])
    if unexpected:
        findings.append(_finding("unexpected-primitives", values=unexpected))
    errors = sum(item["severity"] == "error" for item in findings)
    warnings = sum(item["severity"] == "warning" for item in findings)
    unsupported = sum(item["severity"] == "unsupported" for item in findings)
    return {"name": footprint.get("name"), "package": package,
            "passed": errors == 0 and (unsupported == 0 or not policy.get("require_complete", True)),
            "counts": {"errors": errors, "warnings": warnings, "unsupported": unsupported},
            "findings": findings,
            "authority": "geometry derived only from native Altium inspection fields"}


def validate_footprints(footprints: Iterable[dict], policy: dict | None = None) -> dict:
    results = [validate_footprint(item, policy) for item in footprints]
    return {"passed": all(item["passed"] for item in results), "footprints": results,
            "counts": {"footprints": len(results),
                       "failed": sum(not item["passed"] for item in results),
                       "errors": sum(item["counts"]["errors"] for item in results),
                       "warnings": sum(item["counts"]["warnings"] for item in results),
                       "unsupported": sum(item["counts"]["unsupported"] for item in results)}}
