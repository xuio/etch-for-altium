"""Pad-shape convention of the drawing profile (``footprint.pad_shape``, docs/DRAWING-PROFILE.md, owner H196).

Rounded lands only on IC lead families (SOIC/SOP/SSOP/TSSOP/MSOP/QSOP/SOJ, QFP, PLCC) and on the signal pins of
no-lead packages (QFN, DFN, SON, LCC); every other SMD package (SOT/SC70, SOD, DPAK/D2PAK, chip and molded passives)
gets rectangular lands. The family comes from the IPC-7351 footprint name prefix (the names Altium's IPC Compliant
Footprint Wizard writes; ``rounded_name_prefixes`` / ``rectangular_name_prefixes``, the longest prefix wins); a name
that matches neither list is decided by the land aspect ratio (``aspect_ratio_fallback``). The exposed / die-attach
pad stays rectangular; BGAs and connectors (``ungoverned_name_prefixes``, or all-round lands) and through-hole pads are not touched.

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


ROUNDED, RECTANGULAR = "rounded", "rectangular"


def _prefix_match(upper: str, prefixes) -> int:
    return max((len(str(p)) for p in prefixes or [] if upper.startswith(str(p).upper())), default=0)


def _median_aspect(pads: list[dict], profile=None) -> float | None:
    """Median length / width of the SMD signal lands (exposed pads left out); None when every land is round."""
    from .footprint_quality import bounds, is_exposed_pad
    smd = [pad for pad in pads if _is_smd(pad)]
    ratios = []
    for pad in smd:
        box = bounds(pad)
        if box is None or is_exposed_pad(pad, smd, profile):
            continue
        w, h = box[2] - box[0], box[3] - box[1]
        if min(w, h) > 0:
            ratios.append(max(w, h) / min(w, h))
    if not ratios:
        return None
    if all(_pad_shape(pad) in _ROUNDED for pad in smd) and max(ratios) < 1.0 + 1e-6:
        return None     # BGA-style round lands
    ratios.sort()
    return ratios[len(ratios) // 2]


def family(name: str, description: str = "", profile=None, pads: list[dict] | None = None) -> str | None:
    """``rounded``, ``rectangular`` or None (not governed) for a footprint.

    The IPC-7351 name prefix decides first (longest match over ``rounded_name_prefixes`` and
    ``rectangular_name_prefixes``; ``ungoverned_name_prefixes`` -> None); a name matching no list is decided by the
    median land aspect ratio of the expanded ``pads`` (``aspect_ratio_fallback.min_length_to_width``, None without
    pads or when the fallback is off).
    """
    rule = _rule(profile)
    upper = str(name or "").upper()
    ungoverned = _prefix_match(upper, rule.get("ungoverned_name_prefixes"))
    rounded = _prefix_match(upper, rule.get("rounded_name_prefixes"))
    rectangular = _prefix_match(upper, rule.get("rectangular_name_prefixes"))
    best = max(ungoverned, rounded, rectangular)
    if best:
        return None if ungoverned == best else ROUNDED if rounded > rectangular else RECTANGULAR
    fallback = rule.get("aspect_ratio_fallback") or {}
    if not pads or not fallback.get("enabled", True) or "min_length_to_width" not in fallback:
        return None
    ratio = _median_aspect(pads, profile)
    if ratio is None:
        return None
    return ROUNDED if ratio >= float(fallback["min_length_to_width"]) - 1e-9 else RECTANGULAR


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
    return fam


def _copper(primitives: list[dict]) -> list[dict]:
    return [item for item in primitives if item.get("kind") == "pad"
            and str(item.get("layer", "")).replace(" ", "").lower() in {"toplayer", "bottomlayer", "multilayer"}]


def pad_shape_findings(name: str, primitives: list[dict], profile=None, description: str = "") -> list[dict]:
    """footprint.pad_shape: a land whose shape is not the one its family (or aspect ratio) wants, or a rounded exposed pad."""
    rule = _rule(profile)
    if not rule or not rule.get("enabled", True) or _exempt(name, rule):
        return []
    pads = _copper(primitives)
    fam = family(name, description, profile, pads)
    if fam is None:
        return []
    out = []
    for pad in pads:
        expected = _expected(pad, pads, fam, profile)
        if expected is None:
            continue
        rounded = _rounded(pad, rule)
        if expected == "rounded" and not rounded:
            out.append({"footprint": name, "check": "pad_shape", "pad": str(pad.get("designator")),
                        "reason": f"{_pad_shape(pad)} land in an IC lead family package; the profile wants rounded "
                                  f"signal pads (corner radius {rule.get('min_corner_radius_percent', 100)} %)"})
        elif expected == "rectangular" and _pad_shape(pad) != "rectangular":
            out.append({"footprint": name, "check": "pad_shape", "pad": str(pad.get("designator")),
                        "reason": "the exposed / die-attach pad stays rectangular" if fam == ROUNDED
                                  else f"{_pad_shape(pad)} land in a package outside the IC lead families; the profile "
                                  "wants rectangular lands (footprint.pad_shape, owner H196)"})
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
        long_form = expanded.get(resource.get("address") or name, {}).get("spec", {}).get("primitives", [])
        long_pads = _copper(long_form)
        fam = family(name, resource.get("spec", {}).get("description", ""), profile, long_pads)
        if fam is None:
            continue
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
            elif expected == "rectangular" and _pad_shape(full) != "rectangular":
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
