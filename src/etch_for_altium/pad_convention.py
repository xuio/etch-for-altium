"""Pad-shape convention of the drawing profile (``footprint.pad_shape``, docs/DRAWING-PROFILE.md).

Leaded SMD packages (gull-wing and J-lead: SOIC, SOP/SSOP/TSSOP, QFP, SOT, SOD, DPAK ...) and the signal pins of
no-lead packages (QFN, DFN, SON ...) get rounded lands; the exposed / die-attach pad of a no-lead package stays
rectangular. Small SOT/SC70 (pitch <= 0.95 mm) and small SOD (lead span <= 2.6 mm) packages keep rectangular lands
(``rectangular_small``, the more specific match wins over the leaded family). The family comes from the IPC-7351 footprint name prefix (the names Altium's IPC Compliant Footprint
Wizard writes). Chip passives, BGAs and through-hole pads are not touched.

:func:`apply_to_bundle` rewrites a PcbLib bundle (short or long form) in place; :func:`pad_shape_findings` is the
footprint lint (``check: pad_shape``) on expanded primitives.
"""

from __future__ import annotations

import copy
import re
from typing import Any

_SHAPE_KEYS = ("shape", "top_shape", "mid_shape", "bottom_shape")
_ROUNDED = {"rounded", "round", "eRounded".lower()}
_ROUNDED_RECT = {"roundedrectangular", "roundrect", "roundedrect", "rounded-rectangular", "eroundedrectangular"}


def _rule(profile=None) -> dict:
    from . import drawing_profile
    return (profile or drawing_profile.active()).get("footprint.pad_shape")


def _exempt(name: str, rule: dict) -> bool:
    return any(str(item.get("target")) == name for item in rule.get("exempt_footprints") or [])


_IPC_PITCH = re.compile(r"(\d+)P")          # SOT95P280X145-5N: pitch 95 x 0.01 mm
_IPC_SPAN = re.compile(r"(\d\d)(\d\d)X")     # SOD2513X100N: lead span 25 x 0.1 mm, body width 13 x 0.1 mm
SMALL = "rectangular_small"


def _small_match(upper: str, rule: dict) -> int:
    """Length of the ``rectangular_small`` match on an upper-case name (0 = none).

    IPC-7351 names: ``<prefix><pitch>P...`` with the pitch in 0.01 mm (``ipc_pitch_name_prefixes``, at most
    ``max_pitch_mm``) and ``<prefix><span><width>X...`` with lead span and body width in 0.1 mm
    (``ipc_span_name_prefixes``, span at most ``max_span_mm``). Plain names (``name_prefixes``) match when no
    digit follows, so SOT23 never matches SOT230P... (SOT-223).
    """
    small = rule.get("rectangular_small") or {}
    if not small or not small.get("enabled", True):
        return 0
    best = 0
    for prefix in small.get("ipc_pitch_name_prefixes") or []:
        prefix = str(prefix).upper()
        hit = _IPC_PITCH.match(upper, len(prefix)) if upper.startswith(prefix) else None
        if hit and int(hit.group(1)) / 100 <= float(small.get("max_pitch_mm", 0)) + 1e-9:
            best = max(best, hit.end())
    for prefix in small.get("ipc_span_name_prefixes") or []:
        prefix = str(prefix).upper()
        hit = _IPC_SPAN.match(upper, len(prefix)) if upper.startswith(prefix) else None
        if hit and int(hit.group(1)) / 10 <= float(small.get("max_span_mm", 0)) + 1e-9:
            best = max(best, hit.end())
    for prefix in small.get("name_prefixes") or []:
        prefix = str(prefix).upper()
        if upper.startswith(prefix) and not upper[len(prefix):len(prefix) + 1].isdigit():
            best = max(best, len(prefix))
    return best


def family(name: str, description: str = "", profile=None) -> str | None:
    """``leaded``, ``no_lead``, ``rectangular_small`` or None for a footprint name (IPC-7351 prefix, longest match wins)."""
    rule = _rule(profile)
    upper = str(name or "").upper()
    best: tuple[int, str] | None = None
    for kind, key in (("leaded", "leaded_name_prefixes"), ("no_lead", "no_lead_name_prefixes")):
        for prefix in rule.get(key) or []:
            if upper.startswith(str(prefix).upper()) and (best is None or len(prefix) > best[0]):
                best = (len(prefix), kind)
    small = _small_match(upper, rule)
    if small and (best is None or small >= best[0]):
        best = (small, SMALL)
    return best[1] if best else None


def _is_smd(pad: dict) -> bool:
    hole = pad.get("hole_size_internal", pad.get("hole_size", 0))
    if isinstance(hole, str):
        return hole.strip().rstrip("mil").rstrip("m").strip() in {"", "0", "0.0"}
    return not hole


def _pad_shape(pad: dict) -> str:
    return str(pad.get("shape") or pad.get("top_shape") or "rectangular").lower()


def _rounded(pad: dict, rule: dict) -> bool:
    shape = _pad_shape(pad)
    if shape in _ROUNDED:
        return True
    if shape in _ROUNDED_RECT:
        radius = pad.get("corner_radius_internal")
        smaller = min(int(pad.get("x_size_internal") or 0), int(pad.get("y_size_internal") or 0))
        if radius is None or not smaller:
            return True   # short form without sizes in internal units: accept the shape
        return 200 * int(radius) >= int(rule.get("min_corner_radius_percent", 100)) * smaller - 2
    return False


def _expected(pad: dict, pads: list[dict], fam: str, profile=None) -> str | None:
    """``rounded`` / ``rectangular`` for a pad the rule governs, None for a pad it leaves alone."""
    from .footprint_quality import is_exposed_pad
    if not _is_smd(pad):
        return None
    if is_exposed_pad(pad, pads, profile):
        return "rectangular" if _rule(profile).get("exposed_pad") == "rectangular" else None
    if fam == SMALL:
        return "rectangular"
    return "rounded"


def _copper(primitives: list[dict]) -> list[dict]:
    return [item for item in primitives if item.get("kind") == "pad"
            and str(item.get("layer", "")).replace(" ", "").lower() in {"toplayer", "bottomlayer", "multilayer"}]


def pad_shape_findings(name: str, primitives: list[dict], profile=None, description: str = "") -> list[dict]:
    """footprint.pad_shape: a rectangular signal land in a leaded or no-lead family, or a rounded exposed pad."""
    rule = _rule(profile)
    if not rule or not rule.get("enabled", True) or _exempt(name, rule):
        return []
    fam = family(name, description, profile)
    if fam is None:
        return []
    pads = _copper(primitives)
    out = []
    for pad in pads:
        expected = _expected(pad, pads, fam, profile)
        if expected is None:
            continue
        rounded = _rounded(pad, rule)
        if expected == "rounded" and not rounded:
            out.append({"footprint": name, "check": "pad_shape", "pad": str(pad.get("designator")),
                        "reason": f"{_pad_shape(pad)} land in a {fam.replace('_', '-')} package; the profile wants rounded "
                                  f"signal pads (corner radius {rule.get('min_corner_radius_percent', 100)} %)"})
        elif expected == "rectangular" and _pad_shape(pad) != "rectangular":
            out.append({"footprint": name, "check": "pad_shape", "pad": str(pad.get("designator")),
                        "reason": f"{_pad_shape(pad)} land in a small SOT/SC70/SOD package; the profile wants rectangular "
                                  "lands (footprint.pad_shape.rectangular_small)" if fam == SMALL
                                  else "the exposed / die-attach pad stays rectangular"})
    return out


def apply_to_bundle(bundle: dict, profile=None) -> tuple[dict, list[dict]]:
    """A copy of ``bundle`` with the profile pad shape on every governed pad, and one row per changed pad."""
    from .library_form import expand
    rule = _rule(profile)
    out = copy.deepcopy(bundle)
    changes: list[dict] = []
    if not rule or not rule.get("enabled", True):
        return out, changes
    expanded = {r.get("address") or r.get("name"): r for r in expand(bundle).get("resources", [])}
    for resource in out.get("resources", []):
        if resource.get("kind") != "footprint" or _exempt(resource.get("name", ""), rule):
            continue
        name = resource.get("name", "")
        fam = family(name, resource.get("spec", {}).get("description", ""), profile)
        if fam is None:
            continue
        long_form = expanded.get(resource.get("address") or name, {}).get("spec", {}).get("primitives", [])
        long_pads = _copper(long_form)
        short = [item for item in resource.get("spec", {}).get("primitives", []) if item.get("kind") == "pad"]
        if len(short) != len(long_pads):
            raise ValueError(f"{name}: pad count differs between the bundle and its expanded form")
        for pad, full in zip(short, long_pads):
            expected = _expected(full, long_pads, fam, profile)
            if expected == "rounded" and not _rounded(full, rule):
                before = _pad_shape(full)
                for key in _SHAPE_KEYS:
                    if key in pad or key == "shape":
                        pad[key] = rule.get("shape", "rounded")
                pad.pop("corner_radius", None)
                pad.pop("corner_radius_internal", None)
                changes.append({"footprint": name, "pad": str(pad.get("designator")), "from": before,
                                "to": rule.get("shape", "rounded")})
            elif expected == "rectangular" and fam == SMALL and _pad_shape(full) != "rectangular":
                before = _pad_shape(full)
                for key in _SHAPE_KEYS:
                    if key in pad or key == "shape":
                        pad[key] = "rectangular"
                pad.pop("corner_radius", None)
                pad.pop("corner_radius_internal", None)
                changes.append({"footprint": name, "pad": str(pad.get("designator")), "from": before,
                                "to": "rectangular"})
    return out, changes


def summary(changes: list[dict]) -> dict[str, Any]:
    per: dict[str, int] = {}
    for row in changes:
        per[row["footprint"]] = per.get(row["footprint"], 0) + 1
    squared = sum(1 for row in changes if row.get("to") == "rectangular")
    return {"pads_rounded": len(changes) - squared, "pads_rectangular": squared, "footprints": per}
