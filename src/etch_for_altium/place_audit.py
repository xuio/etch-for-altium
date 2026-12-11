"""Offline placement audit (`etch pcb place-audit`, PLACE-AUDIT1A): decoupling-cap placement and passive sizes.

Input is the board copper geometry every `etch pcb` query reads (a ``pcb.copper.inspect`` result .json, or a .PcbDoc
fetched once read-only and cached): pads with nets, positions, sides and sizes; vias; components with their footprint
``pattern``. Advisory only: findings never block, the CLI exits 0 with findings.

(a) Decoupling: a two-pad C* part with one pad on a ground net and the other on net P, where an IC (U*) has a pad on P, and P is a
    supply net: an IC pin on P has electrical type power (when the pads carry `electrical_type`), else P matches
    ``placement.decoupling.supply_net_patterns`` (case-insensitive globs). NRST/OSC caps are not decoupling caps.
    Served pin = the IC pad on P nearest the cap's P pad (edge to edge). Reported per cap: served pin, edge-to-edge
    distance, same side, edge distance from the cap's ground pad to the nearest ground via; per served pin whether the
    smallest-valued cap sits nearest (values from the component ``value``/``comment``/``parameters`` or
    ``--annotations``; unknown values are not judged).
(b) Passive size: R*/C*/L* footprints larger than ``placement.passive_size.default``; size from IPC names
    (RESC/CAPC/INDC + metric code, e.g. CAPC1005 = 0402) or a plain imperial code in the name (0402, 0603, R_0805...).
    A part with a ``size_reason`` (component field, its ``parameters``, or ``--annotations``) is not a finding.
"""
from __future__ import annotations

import fnmatch
import json
import re
from typing import Any

from . import etch_lengths, place_channels
from .etch_spatial import item_gap, pad_item
from .netgraph import ground_class

SCHEMA = "org.etch.pcb-place-audit"
VERSION = "1.1.0"
IMPERIAL = ("01005", "0201", "0402", "0603", "0805", "1206", "1210", "1812", "2010", "2512")
METRIC = {"0402": "01005", "0603": "0201", "1005": "0402", "1608": "0603", "2012": "0805", "3216": "1206",
          "3225": "1210", "4532": "1812", "5025": "2010", "6332": "2512"}
DEFAULTS = {"max_pin_distance": "1.0mm", "same_side": True, "max_gnd_via_distance": "0.5mm", "passive_default": "0402",
            "supply_net_patterns": ("VCC*", "VDD*", "VBAT*", "VBUS*", "VIN*", "VREF*", "AVDD*", "DVDD*", "+*V*", "*3V3*",
                                    "*5V*", "*1V8*", "*1V2*"),
            "track_width": "0.2mm", "clearance": "0.2mm", "max_channel_width": "2.0mm", "via_diameter": "0.6mm",
            "escape_length": "1.5mm", "fine_pitch_max": "0.8mm"}
PLAN_KEYS = {"track_width": "placement.channels.track_width", "clearance": "placement.channels.clearance",
             "max_channel_width": "placement.channels.max_width", "via_diameter": "placement.escape.via_diameter",
             "escape_length": "placement.escape.length", "fine_pitch_max": "placement.escape.fine_pitch_max"}
_IPC = re.compile(r"(?:RES|CAP|IND)[A-Z]{0,2}C?(\d{4})X", re.I)
_PLAIN = re.compile(r"(?<!\d)(01005|0201|0402|0603|0805|1206|1210|1812|2010|2512)(?!\d)")
_VALUE = re.compile(r"^\s*(\d+(?:\.\d+)?)\s*([pnuµμm]?)(?:F)?", re.I)
_SCALE = {"": 1.0, "p": 1e-12, "n": 1e-9, "u": 1e-6, "µ": 1e-6, "μ": 1e-6, "m": 1e-3}


def passive_size(pattern: str | None) -> str | None:
    """Imperial size code of a chip passive footprint name, or None when the name carries none."""
    text = str(pattern or "")
    hit = _IPC.search(text)
    if hit and hit.group(1) in METRIC:
        return METRIC[hit.group(1)]
    hit = _PLAIN.search(text)
    return hit.group(1) if hit else None


def parse_farads(text: Any) -> float | None:
    hit = _VALUE.match(str(text or ""))
    if not hit:
        return None
    unit = hit.group(2)
    return float(hit.group(1)) * _SCALE[unit if unit in ("µ", "μ") else unit.lower()]


def profile_thresholds(profile: Any = None) -> dict[str, Any]:
    """The audit thresholds from the drawing profile ``placement`` section (falls back to the built-in defaults)."""
    from . import drawing_profile
    p = profile or drawing_profile.active()
    keys = {"max_pin_distance": "placement.decoupling.max_pin_distance", "same_side": "placement.decoupling.same_side",
            "max_gnd_via_distance": "placement.decoupling.max_gnd_via_distance",
            "passive_default": "placement.passive_size.default",
            "supply_net_patterns": "placement.decoupling.supply_net_patterns", **PLAN_KEYS}
    return {name: p.get(dotted, DEFAULTS[name]) for name, dotted in keys.items()}


def supply_net(net: str, ic_net_pads: list[dict[str, Any]], patterns: Any) -> bool:
    """True when ``net`` is a supply: an IC pin on it is of electrical type power (when typed), else a name glob hit."""
    types = [str(p.get("electrical_type") or "").strip().lower() for p in ic_net_pads]
    if any(types):
        return any(t.startswith("power") for t in types)
    pats = [patterns] if isinstance(patterns, str) else list(patterns or ())
    return any(fnmatch.fnmatchcase(net.upper(), str(pat).upper()) for pat in pats)


def _mm(value: Any, what: str) -> float:
    return etch_lengths.parse_length(value, what) / 1_000_000


def _side(pad: dict[str, Any], component: dict[str, Any] | None) -> str:
    if pad.get("side") in ("top", "bottom"):
        return pad["side"]
    layer = str((component or {}).get("layer") or "")
    return "bottom" if layer.lower().startswith("bottom") else "top"


def _field(component: dict[str, Any], annotation: dict[str, Any], *names: str) -> Any:
    params = component.get("parameters") if isinstance(component.get("parameters"), dict) else {}
    for name in names:
        for source in (annotation, component, params):
            if source.get(name) not in (None, ""):
                return source[name]
    return None


def _item(pad: dict[str, Any]):
    layers = pad.get("layers") or ["Top Layer"]
    return pad_item(pad, layers[0])


def _gap(a, b) -> float | None:
    return None if a is None or b is None else max(0.0, item_gap(a, b)[0])


def audit(geometry: dict[str, Any], thresholds: dict[str, Any] | None = None, annotations: dict[str, Any] | None = None,
          profile: Any = None) -> dict[str, Any]:
    t = {**DEFAULTS, **profile_thresholds(profile), **(thresholds or {})}
    max_pin, max_via = _mm(t["max_pin_distance"], "max_pin_distance"), _mm(t["max_gnd_via_distance"], "max_gnd_via_distance")
    default_size = str(t["passive_default"])
    if default_size not in IMPERIAL:
        raise ValueError(f"placement.passive_size.default {default_size!r}: not one of {', '.join(IMPERIAL)}")
    notes = (annotations or {}).get("parts") or {}
    components = {c.get("designator"): c for c in geometry.get("components") or [] if c.get("designator")}
    by_part: dict[str, list[dict[str, Any]]] = {}
    for pad in geometry.get("pads") or []:
        by_part.setdefault(str(pad.get("designator") or ""), []).append(pad)
    ic_pads: dict[str, list[dict[str, Any]]] = {}
    for ref, pads in by_part.items():
        if ref.upper().startswith("U"):
            for pad in pads:
                if pad.get("net") and not ground_class(pad["net"]):
                    ic_pads.setdefault(pad["net"], []).append(pad)
    gnd_vias = []
    for via in geometry.get("vias") or []:
        if via.get("x_mm") is not None and via.get("diameter_mm") and ground_class(str(via.get("net") or "")):
            from .etch_spatial import Item
            gnd_vias.append(Item("via", via.get("net"), "via", via.get("unique_id") or "?",
                                 [(via["x_mm"], via["y_mm"], via["x_mm"], via["y_mm"], via["diameter_mm"] / 2)]))
    findings: list[dict[str, Any]] = []
    rows: list[dict[str, Any]] = []
    for ref in sorted(by_part, key=lambda r: (re.sub(r"\d+", "", r), int(re.sub(r"\D", "", r) or 0))):
        pads = by_part[ref]
        if not ref.upper().startswith("C") or len(pads) != 2:
            continue
        gnd = [p for p in pads if ground_class(str(p.get("net") or ""))]
        power = [p for p in pads if p.get("net") and not ground_class(str(p["net"]))]
        if len(gnd) != 1 or len(power) != 1 or power[0]["net"] not in ic_pads \
                or not supply_net(power[0]["net"], ic_pads[power[0]["net"]], t["supply_net_patterns"]):
            continue
        cpad, gpad, comp = power[0], gnd[0], components.get(ref) or {}
        citem = _item(cpad)
        served = min(ic_pads[cpad["net"]], key=lambda p: _gap(citem, _item(p)) if _item(p) else float("inf"))
        dist = _gap(citem, _item(served))
        ic_comp = components.get(served.get("designator")) or {}
        same = _side(cpad, comp) == _side(served, ic_comp)
        gitem = _item(gpad)
        via_d = min((_gap(gitem, v) for v in gnd_vias), default=None) if gitem else None
        value = _field(comp, notes.get(ref) or {}, "value", "comment")
        row = {"cap": ref, "net": cpad["net"], "served": f"{served.get('designator')}.{served.get('pin')}",
               "pin_distance_mm": None if dist is None else round(dist, 3), "same_side": same,
               "gnd_via_distance_mm": None if via_d is None else round(via_d, 3), "value": value,
               "farads": parse_farads(value), "checks": []}
        if dist is not None and dist > max_pin + 1e-9:
            row["checks"].append("DECOUPLING_PIN_DISTANCE")
        if t["same_side"] and not same:
            row["checks"].append("DECOUPLING_SIDE")
        if via_d is None or via_d > max_via + 1e-9:
            row["checks"].append("DECOUPLING_GND_VIA")
        rows.append(row)
    pins: dict[str, list[dict[str, Any]]] = {}
    for row in rows:
        pins.setdefault(row["served"], []).append(row)
    for pin, group in sorted(pins.items()):
        known = [r for r in group if r["farads"] is not None and r["pin_distance_mm"] is not None]
        if len(known) < 2:
            continue
        smallest = min(r["farads"] for r in known)
        nearest = min(r["pin_distance_mm"] for r in known)
        ok = any(r["farads"] == smallest and r["pin_distance_mm"] == nearest for r in known)
        for r in group:
            r["smallest_nearest"] = ok
        if not ok:
            first = min(known, key=lambda r: r["pin_distance_mm"])
            first["checks"].append("DECOUPLING_VALUE_ORDER")
    for row in rows:
        row.pop("farads")
        for code in row["checks"]:
            text = {"DECOUPLING_PIN_DISTANCE": f"{row['pin_distance_mm']} mm from {row['served']} (max {max_pin} mm)",
                    "DECOUPLING_SIDE": f"not on the side of {row['served']}",
                    "DECOUPLING_GND_VIA": (f"ground via {row['gnd_via_distance_mm']} mm from its GND pad (max {max_via} mm)"
                                           if row["gnd_via_distance_mm"] is not None else "no ground via found"),
                    "DECOUPLING_VALUE_ORDER": f"the smallest value on {row['served']} is not the nearest cap"}[code]
            findings.append({"code": code, "part": row["cap"], "message": f"{row['cap']}: {text}"})
    by_size: dict[str, int] = {}
    reasoned = unknown = 0
    limit = IMPERIAL.index(default_size)
    for ref in sorted(by_part):
        if not ref[:1].upper() in ("R", "C", "L") or not re.match(r"^[RCL]\d", ref.upper()):
            continue
        comp = components.get(ref) or {}
        size = passive_size(comp.get("pattern") or comp.get("footprint"))
        if size is None:
            unknown += 1
            continue
        by_size[size] = by_size.get(size, 0) + 1
        if IMPERIAL.index(size) > limit:
            reason = _field(comp, notes.get(ref) or {}, "size_reason")
            if reason:
                reasoned += 1
            else:
                findings.append({"code": "PASSIVE_SIZE", "part": ref,
                                 "message": f"{ref}: {size} is larger than the default {default_size} and has no size_reason"})
    rules = {f"{k}_mm": round(_mm(t[k], PLAN_KEYS[k]), 6) for k in ("track_width", "clearance", "via_diameter", "escape_length")}
    rules.update(max_channel_width_mm=round(_mm(t["max_channel_width"], PLAN_KEYS["max_channel_width"]), 6),
                 fine_pitch_max_mm=round(_mm(t["fine_pitch_max"], PLAN_KEYS["fine_pitch_max"]), 6))
    plan, plan_findings = place_channels.plan(geometry, rules)
    findings += plan_findings
    by_code: dict[str, int] = {}
    for f in findings:
        by_code[f["code"]] = by_code.get(f["code"], 0) + 1
    return {"schema": SCHEMA, "version": VERSION, "status": "advisory",
            "thresholds": {"max_pin_distance_mm": max_pin, "same_side": bool(t["same_side"]),
                           "max_gnd_via_distance_mm": max_via, "passive_default": default_size,
                           "supply_net_patterns": list(t["supply_net_patterns"] or ())},
            "decoupling": rows,
            "passives": {"by_size": dict(sorted(by_size.items(), key=lambda kv: IMPERIAL.index(kv[0]))),
                         "unknown_size": unknown, "reasoned": reasoned},
            "summary": {"decoupling_caps": len(rows), "findings": len(findings), "by_code": by_code,
                        "channels": len(plan["channels"]), "congested_channels": sum(1 for c in plan["channels"] if c["overflow"]),
                        "congestion_score": plan["congestion_score"]},
            "findings": findings, "plan": plan}


def write_plan(value: dict[str, Any], path: str) -> None:
    """Write the placement-plan.json part of an audit result (schemas/placement-plan.schema.json)."""
    from pathlib import Path
    Path(path).expanduser().write_text(json.dumps(value["plan"], indent=2) + "\n", encoding="utf-8")


def format_text(value: dict[str, Any]) -> list[str]:
    s, t = value["summary"], value["thresholds"]
    lines = [f"place-audit (advisory): {s['decoupling_caps']} decoupling caps, {s['findings']} findings "
             f"(max pin {t['max_pin_distance_mm']} mm, via {t['max_gnd_via_distance_mm']} mm, default {t['passive_default']})"]
    for row in value["decoupling"]:
        lines.append(f"  {row['cap']} -> {row['served']} {row['net']}: {row['pin_distance_mm']} mm, "
                     f"{'same side' if row['same_side'] else 'OTHER SIDE'}, via {row['gnd_via_distance_mm']} mm"
                     + (f"  [{', '.join(row['checks'])}]" if row["checks"] else ""))
    lines.append("  passives: " + ", ".join(f"{k} x{v}" for k, v in value["passives"]["by_size"].items())
                 + f"; unknown size {value['passives']['unknown_size']}, with reason {value['passives']['reasoned']}")
    lines += [f"  {f['code']}: {f['message']}" for f in value["findings"] if f["code"] == "PASSIVE_SIZE"]
    plan = value.get("plan") or {}
    lines.append(f"  channels: {len(plan.get('channels') or [])}, congested {s.get('congested_channels', 0)}, "
                 f"congestion score {plan.get('congestion_score', 0)}")
    for row in plan.get("escape") or []:
        lines.append(f"  escape {row['ic']} ({row['layer']}, pitch {row['pitch_mm']} mm): {row['pins']} pins, top {row['top']}, "
                     f"via {len(row['via'])}, blocked {len(row['blocked'])}")
    lines += [f"  {f['code']}: {f['message']}" for f in value["findings"] if f["code"].startswith("PLACE_")]
    return lines


def run(args: Any, bridge_factory: Any) -> int:
    import sys
    from . import drawing_profile, etch_spatial
    result, _ = etch_spatial.load_geometry(args.source, bridge_factory=bridge_factory, no_cache=getattr(args, "no_cache", False),
                                           log=lambda m: print(m, file=sys.stderr))
    annotations = None
    if getattr(args, "annotations", None):
        with open(args.annotations, encoding="utf-8") as handle:
            annotations = json.load(handle)
    profile = drawing_profile.load(args.drawing_profile) if getattr(args, "drawing_profile", None) else drawing_profile.active()
    value = audit(result, annotations=annotations, profile=profile)
    if getattr(args, "plan_out", None):
        write_plan(value, args.plan_out)
    print(json.dumps(value, indent=2) if args.json else "\n".join(format_text(value)))
    return 0
