"""Executable symbol style lint (docs/SYMBOL-STYLE.md).

Works on full-form SchLib primitives (Altium internal units, integer enums and BGR colour integers): a
library bundle read back with ``etch pull``, a desired bundle, or a managed SchLib write request. Each
finding carries a rule id; :func:`lint_bundle` covers every symbol of a bundle.
"""

from __future__ import annotations

import math
import re
from typing import Any, Iterable

from . import symbol_style as style
from .drawing_profile import DrawingProfile

MIL = 10_000
DIRECTION = {0: (1, 0), 1: (0, 1), 2: (-1, 0), 3: (0, -1)}
ELECTRICAL_TYPE = {"input": 0, "bidirectional": 1, "output": 2, "open_collector": 3, "passive": 4, "hiz": 5,
                   "open_emitter": 6, "power": 7}
# Name rules for pins whose electrical type is not Power (a ground pin drawn as Passive, an exposed pad, a shield).
GROUND = re.compile(r"^(A|D|P|S)?(GND|VSS|VEE|DAP|SHIELD|SH|CHASSIS|EP)(\b|_|$)")
POWER = 7  # pin electrical type Power
# A Power pin is a ground when a ground token appears anywhere in its name (PLL_AVSS, VSSQ, VSSR, DDR_GND, GNDA,
# 0V, RTN) or it is a pad/shield/chassis return; a regulator output rail (VOUT, OUT, LX, SW) is drawn with the
# outputs and judged as a signal; every other Power pin is a supply (DDR_CH0_VDDQ, HDMI_RX_AVDD0V75, BST, VEE).
GROUND_TOKEN = re.compile(r"GND|GROUND|VSS|(^|[_\W])0V($|[_\W])|(^|[_\W\d])(RTN|RETURN)($|[_\W\d])")
POWER_RETURN = re.compile(r"^(DAP|SHIELD|SH|CHASSIS|EP)(\b|_|\d|$)")
POWER_OUTPUT = re.compile(r"^(V?OUT|LX|SW)(\b|_|\d|[+-]|$)")


def _rgb(value: Any) -> str:
    if isinstance(value, str): return value.upper()
    value = int(value or 0)
    return f"#{value & 0xFF:02X}{(value >> 8) & 0xFF:02X}{(value >> 16) & 0xFF:02X}"


def _mil(value: int) -> float:
    return value / MIL


def _pt(value: list[int]) -> tuple[float, float]:
    return _mil(value[0]), _mil(value[1])


def _plain(name: str) -> str:
    return name.replace("\\", "")


def _segments(item: dict) -> list[tuple[tuple[float, float], tuple[float, float]]]:
    kind = item.get("kind")
    if kind == "line": return [(_pt(item["at_internal"]), _pt(item["corner_internal"]))]
    if kind in ("polyline", "polygon"):
        points = [_pt(p) for p in item.get("vertices_internal", [])]
        return list(zip(points, points[1:]))
    if kind == "rectangle":
        (x1, y1), (x2, y2) = _pt(item["at_internal"]), _pt(item["corner_internal"])
        corners = [(x1, y1), (x2, y1), (x2, y2), (x1, y2), (x1, y1)]
        return list(zip(corners, corners[1:]))
    return []


def _distance(p: tuple[float, float], seg: tuple[tuple[float, float], tuple[float, float]]) -> float:
    (x1, y1), (x2, y2) = seg
    dx, dy = x2 - x1, y2 - y1
    t = 0.0 if dx == dy == 0 else max(0.0, min(1.0, ((p[0] - x1) * dx + (p[1] - y1) * dy) / (dx * dx + dy * dy)))
    return math.hypot(p[0] - (x1 + t * dx), p[1] - (y1 + t * dy))


def _role(pin: dict, r: "style.Rules | None" = None) -> str:
    """Supply, ground or signal. A bootstrap pin (``symbol.pin_semantics.bootstrap_pins``: BST of any type, BOOT when
    Power or Passive, so an MCU BOOT0 strap input stays a signal) takes the profile's role, a supply by default. Then
    the electrical type decides: a Power pin is a ground (ground token anywhere in the name, or a pad/shield/chassis
    return), a signal when it is a regulator output rail, else a supply. Pins of any other type keep the name rule:
    a start-anchored ground name is a ground; they are never a supply."""
    r = r or style.rules()
    name = _plain(str(pin.get("name", ""))).upper()
    electrical = int(pin.get("electrical", 4))
    if (r.bootstrap_name and r.bootstrap_name.match(name)) or (
            r.bootstrap_power_name and electrical in (POWER, ELECTRICAL_TYPE["passive"]) and r.bootstrap_power_name.match(name)):
        return r.bootstrap_role
    if electrical == POWER:
        if GROUND_TOKEN.search(name) or POWER_RETURN.match(name): return "ground"
        return "signal" if POWER_OUTPUT.match(name) else "supply"
    if GROUND.match(name): return "ground"
    return "signal"


def lint_symbol(name: str, primitives: list[dict], profile: DrawingProfile | None = None, *,
                part_class: str | None = None) -> list[dict]:
    """Findings for one symbol given its full-form primitives, judged by the drawing profile. ``part_class`` (a
    connector, LED, crystal ...) checks the default designator prefix; without it the class comes from the prefix
    when that names one class only (a connector prefix, ``QZ``) or from a connector class override."""
    r = style.rules(profile)
    issues: list[dict] = []

    def issue(rule: str, message: str, severity: str = "error") -> None:
        issues.append({"symbol": name, "rule": rule, "severity": severity, "message": message})

    for p in primitives:
        wrong = [f for f in ("start_deg", "end_deg") if p.get("kind") in ("arc", "elliptical-arc") and f in p]
        if wrong:
            issue("L-FIELD", f"{p.get('kind')} uses {', '.join(wrong)}: a SchLib arc takes start_angle_deg and"
                  " end_angle_deg (the host refuses the PcbLib names)")
    if not any(p.get("kind") not in ("designator", "parameter") for p in primitives):
        issue("L-EMPTY", "symbol has no pins or graphics (a placeholder?)", "warning")
        return issues
    designators = [p for p in primitives if p.get("kind") == "designator"]
    prefix = re.sub(r"[?\d]+$", "", str(designators[0].get("value", ""))) if designators else ""
    all_designators = [str(p.get("designator")) for p in primitives if p.get("kind") == "pin"]
    want_font = style.text_font(prefix, all_designators, r.profile)
    if designators:
        cls = part_class or r.prefix_class(prefix) or ("connector" if name in r.connector_overrides else None)
        wrong = r.prefix_finding(cls, prefix)
        if wrong: issue("L-PREFIX", wrong, "warning")
    if not designators:
        issue("L-DESIGNATOR", "no designator primitive")
    for item in designators:
        if item.get("hidden"): issue("L-DESIGNATOR", "designator is hidden")
        if r.auto_position and not item.get("autoposition", True):
            issue("L-DESIGNATOR", "designator is not auto-positioned; the profile auto-positions it")
        if not r.auto_position and (item.get("autoposition", True) or "at_internal" not in item):
            issue("L-DESIGNATOR", "designator is auto-positioned; it needs the fixed house anchor")
        if "color" in item and _rgb(item["color"]) != r.designator_color:
            issue("L-DESIGNATOR", f"designator colour {_rgb(item['color'])}, expected {r.designator_color}")
        font = item.get("font_spec")
        if font and (font.get("name"), font.get("size_internal")) != want_font:
            issue("L-DESIGNATOR", f"designator font {font.get('name')} {font.get('size_internal')}, "
                                  f"expected {want_font[0]} {want_font[1]}")
        if int(item.get("orientation", 0)) != 0: issue("L-DESIGNATOR", "designator is not horizontal")
    parameters = [p for p in primitives if p.get("kind") == "parameter"]
    comment = [p for p in parameters if str(p.get("name", "")).lower() == "comment"]
    if not comment: issue("L-PARAMETER", "no Comment parameter")
    for item in comment:
        if item.get("hidden"): issue("L-PARAMETER", "Comment is hidden")
        if r.auto_position and not item.get("autoposition", True):
            issue("L-PARAMETER", "Comment is not auto-positioned; the profile auto-positions it")
        if not r.auto_position and (item.get("autoposition", True) or "at_internal" not in item):
            issue("L-PARAMETER", "Comment is auto-positioned; it needs the fixed house anchor")
        if "color" in item and _rgb(item["color"]) != r.parameter_color:
            issue("L-PARAMETER", f"Comment colour {_rgb(item['color'])}, expected {r.parameter_color}")
        font = item.get("font_spec")
        if font and (font.get("name"), font.get("size_internal")) != want_font:
            issue("L-PARAMETER", f"Comment font {font.get('name')} {font.get('size_internal')}, "
                                 f"expected {want_font[0]} {want_font[1]}")
    visible = {str(v).lower() for v in r.profile.get("symbol.parameters.visible")}
    if prefix in ("R", "C"):  # passive value text (sheet.passive_value_text): tolerance, voltage rating ...
        from .etch_sheet_lint import passive_visible_parameters
        values = {str(item.get("name", "")): str(item.get("value", "")) for item in parameters}
        visible |= {name.lower() for name in passive_visible_parameters(prefix, values, r.profile)}
    for item in parameters:
        if str(item.get("name", "")).lower() not in visible and not item.get("hidden"):
            issue("L-PARAMETER", f"parameter {item.get('name')} is visible; only designator and comment show")

    for pin in (p for p in primitives if p.get("kind") == "pin"):
        if not r.nc_name.match(_plain(str(pin.get("name", ""))).upper()): continue
        if int(pin.get("electrical", 4)) != ELECTRICAL_TYPE[r.nc_electrical]:
            issue("L-NC", f"no-connect pin {pin.get('designator')} must be {r.nc_electrical}")
        if r.nc_visible and pin.get("hidden"):
            issue("L-NC", f"no-connect pin {pin.get('designator')} is hidden; no-connect pins stay visible")
    parts = sorted({int(p.get("part", 1)) for p in primitives if p.get("kind") == "pin"}) or [1]
    for part in parts:
        _lint_part(name, prefix, part, [p for p in primitives if int(p.get("part", 1)) in (part, 0) and p.get("kind") not in ("designator", "parameter")],
                   [p for p in primitives if p.get("kind") == "pin"], issue, r)
    return issues


def _lint_part(name: str, prefix: str, part: int, prims: list[dict], all_pins: list[dict], issue, r) -> None:
    pins = [p for p in prims if p.get("kind") == "pin"]
    rects = [p for p in prims if p.get("kind") == "rectangle"]
    bodies = [x for x in rects if _rgb(x.get("area_color")) == r.body_fill]
    boxed = bool(bodies)
    graphics = [p for p in prims if p.get("kind") in ("line", "polyline", "polygon", "rectangle", "arc", "ellipse")]
    where = f"part {part}"
    for pin in pins:
        if _rgb(pin.get("color", 0)) != r.pin_color: issue("L-COLOUR", f"pin {pin.get('designator')} is not black")
        name_ = str(pin.get("name", ""))
        if _plain(name_) != _plain(name_).upper(): issue("L-NAME", f"pin {pin.get('designator')} name {name_!r} is not uppercase")
        stem = next((name_[:-len(x)] for x in r.active_low_suffixes if name_.endswith(x)), name_)
        if stem != name_ and not any(str(o.get("name")) == stem + "_P" for o in all_pins):
            issue("L-NAME", f"pin {pin.get('designator')} {name_}: active-low needs the overbar, not a suffix")
        at = _pt(pin["at_internal"]); length = _mil(int(pin["length_internal"])); orient = int(pin.get("orientation", 0))
        dx, dy = DIRECTION[orient]
        hot = (at[0] + dx * length, at[1] + dy * length)
        if hot[0] % r.grid or hot[1] % r.grid:
            issue("L-GRID", f"pin {pin.get('designator')} hot spot {hot} is off the 100 mil grid")
    for item in graphics:
        if item in bodies: continue
        if _rgb(item.get("color")) != r.glyph:
            issue("L-COLOUR", f"{item.get('kind')} in {where} is {_rgb(item.get('color'))}, glyph strokes are {r.glyph}")
        if not boxed and int(item.get("line_width", 0)) != 1:
            issue("L-STROKE", f"glyph {item.get('kind')} in {where} must use the Small stroke")
    if boxed:
        _lint_boxed(name, prefix, part, where, pins, bodies, all_pins, issue, r)
    else:
        _lint_glyph(where, pins, graphics, issue, r)


def _connector_order(symbol: str, r) -> str | None:
    """The order the profile's per-part override names for a connector (``physical``, ``functional``,
    ``opposite-edge``), else None."""
    override = r.connector_overrides.get(symbol)
    if override is None: return None
    return override if override in style.ORDERS else r.connector_orders.get(override)


def _physical_order(symbol: str, pins: list[dict], r) -> bool:
    """A connector drawn in physical order: the profile says so, or its pins run 1..n top to bottom."""
    order = _connector_order(symbol, r)
    if order is not None:
        return order == "physical"
    ordered = sorted(pins, key=lambda p: -p["at_internal"][1])
    keys = [style.designator_key(str(p.get("designator"))) for p in ordered]
    rows = [p["at_internal"][1] for p in ordered]
    contiguous = all(a - b == r.grid * MIL for a, b in zip(rows, rows[1:]))
    return len(pins) > 1 and contiguous and keys == sorted(keys)


def _lint_glyph(where: str, pins: list[dict], graphics: list[dict], issue, r) -> None:
    segments = [seg for item in graphics for seg in _segments(item)]
    for pin in pins:
        des = pin.get("designator")
        if int(pin["length_internal"]) != r.glyph_length * MIL: issue("L-LENGTH", f"glyph pin {des} must be {r.glyph_length} mil")
        if pin.get("show_name", True) or pin.get("show_designator", True):
            issue("L-TEXT", f"glyph pin {des} shows its name or number")
        at = _pt(pin["at_internal"])
        if not segments or min(_distance(at, seg) for seg in segments) > 0.5:
            issue("L-ANCHOR", f"glyph pin {des} does not meet the glyph ({at})")
    if len(pins) == 2:
        if any(int(p.get("orientation", 0)) not in (0, 2) for p in pins):
            issue("L-SIDE", f"two-terminal glyph in {where} must be horizontal")
        else:
            first = min(pins, key=lambda p: str(p.get("designator")))
            if int(first.get("orientation", 0)) != 2: issue("L-SIDE", "pin 1 / A / + belongs on the left")


def _lint_boxed(symbol: str, prefix: str, part: int, where: str, pins: list[dict], bodies: list[dict], all_pins: list[dict],
                issue, r) -> None:
    for body in bodies:
        if _rgb(body.get("color")) != r.body_line or int(body.get("line_width", 0)) != 0 or not body.get("solid"):
            issue("L-COLOUR", f"body in {where} needs {r.body_line} Smallest outline and a solid {r.body_fill} fill")
    (x1, y1), (x2, y2) = _pt(bodies[0]["at_internal"]), _pt(bodies[0]["corner_internal"])
    left, right, bottom, top = min(x1, x2), max(x1, x2), min(y1, y2), max(y1, y2)
    if any(v % r.grid for v in (left, right, bottom, top)): issue("L-BODY", f"body in {where} is off the {r.grid} mil grid")
    if top - bottom > r.max_height:
        issue("L-BODY", f"body in {where} is {top - bottom:g} mil high; the sheet envelope allows {r.max_height}")
    elif top - bottom > r.fit_height and not r.height_exception(symbol, part):
        issue("L-BODY", f"body in {where} is {top - bottom:g} mil high (fit target {r.fit_height}); "
                        "it needs a named atomic-interface exception", "warning")
    want = style.dense_pin_length(prefix, [str(p.get("designator")) for p in all_pins], r.profile)
    columns: dict[str, list[dict]] = {"left": [], "right": []}
    for pin in pins:
        des = pin.get("designator"); orient = int(pin.get("orientation", 0)); at = _pt(pin["at_internal"])
        if int(pin["length_internal"]) != want * MIL: issue("L-LENGTH", f"pin {des} must be {want} mil")
        if not (pin.get("show_name", True) and pin.get("show_designator", True)):
            issue("L-TEXT", f"boxed pin {des} must show its name and number")
        if orient not in (0, 2):
            issue("L-SIDE", f"pin {des} is on the top or bottom edge; boxed symbols use left and right only"); continue
        side = "left" if orient == 2 else "right"
        if at[0] != (left if side == "left" else right):
            issue("L-ANCHOR", f"pin {des} does not start on the {side} body edge (or points into the body)")
        if not bottom < at[1] < top:
            issue("L-ANCHOR", f"pin {des} sits on a body corner or outside the body")
        columns[side].append(pin)
    for col in columns.values(): col.sort(key=lambda p: -p["at_internal"][1])
    occupied = sorted({p["at_internal"][1] for p in pins}, reverse=True)
    if occupied and (_mil(occupied[0]) != top - r.grid or _mil(occupied[-1]) != bottom + r.grid):
        issue("L-BODY", f"body in {where} is not the smallest fit (one empty row above the first and below the last pin)")
    names = {side: [str(p.get("name", "")) for p in col] for side, col in columns.items()}
    need = max(style.body_width(names["left"], names["right"], r.profile), r.reviewed_minimum(symbol, part))
    if right - left < need: issue("L-BODY", f"body in {where} is {right - left:g} mil wide; the pin names need {need}")
    elif right - left > need: issue("L-BODY", f"body in {where} is {right - left:g} mil wide; the smallest fit is {need}")
    if right - left > r.max_width: issue("L-BODY", f"body in {where} exceeds {r.max_width} mil")
    roles = {id(p): _role(p, r) for p in pins}
    channels = r.regulator_channels(symbol)
    connector = r.is_connector_prefix(prefix)
    physical = connector and _physical_order(symbol, pins, r)
    power_unit = pins and all(roles[id(p)] in ("supply", "ground") for p in pins)
    supply_only = power_unit and all(roles[id(p)] == "supply" for p in pins)
    if connector and columns["left"] and columns["right"] and _connector_order(symbol, r) != "opposite-edge":
        issue("L-PLACE", "connector pins belong on one edge (the edge facing the circuit); an opposite-edge-contacts "
                         "connector names that class in symbol.connectors.part_overrides")
    for pin in pins:
        role, side = roles[id(pin)], ("left" if int(pin.get("orientation", 0)) == 2 else "right")
        if connector: continue
        if power_unit:
            if role == "supply" and side != "left" and not (supply_only and r.balance_single_rail[0]):
                issue("L-PLACE", f"power unit: supply {pin.get('name')} goes left")
            if role == "ground" and side != "right" and any(roles[id(p)] == "supply" for p in pins):
                issue("L-PLACE", f"power unit: ground {pin.get('name')} goes right")
        elif role in ("supply", "ground") and side != "left":
            issue("L-PLACE", f"{role} {pin.get('name')} belongs on the left edge")
    if physical:
        return  # physical-order connector: pins 1..n, no functional regrouping (symbol.connectors)
    if not power_unit:
        for col in columns.values():
            seq = [roles[id(p)] for p in col]
            if "supply" in seq and seq[0] != "supply": issue("L-PLACE", "supplies belong at the top of their edge")
            grounds = [i for i, r in enumerate(seq) if r == "ground"]
            if grounds and grounds[-1] != len(seq) - 1: issue("L-PLACE", "grounds belong at the bottom of their edge")
            if grounds and _mil(col[-1]["at_internal"][1]) != bottom + r.grid and not connector:
                issue("L-PLACE", "grounds sit on the bottom row of the body")
            last = [i for i, p in enumerate(col) if r.last_ground.match(_plain(str(p.get("name", ""))).upper())]
            if last and last[-1] != len(col) - 1: issue("L-PLACE", "DAP / shield comes last, below the grounds")
    for col in columns.values():
        for a, b in zip(col, col[1:]):
            if a["at_internal"][1] - b["at_internal"][1] != r.grid * MIL: continue
            ra, rb = roles[id(a)], roles[id(b)]
            na, nb = _plain(str(a.get("name", ""))), _plain(str(b.get("name", "")))
            ua, ub = style.unused_class(na), style.unused_class(nb)
            if r.unused_separate and (ua or ub) and ua != ub:
                issue("L-GROUP", f"{na} and {nb}: NC, DNU, RFU and TEST each form their own group; leave one empty row")
                continue
            # A regulator in part_data.regulator_channel_groups keeps its source channel groups: a channel's input
            # rail next to its output (VCC11 / PLDO1) or channels of one family (PLDO2 / PLDO3) need no empty row.
            in_channel = bool(channels) and ra == rb == "supply" and bool(channels.match(na.upper()) or channels.match(nb.upper()))
            if ((ra != rb) or (ra in ("supply", "ground") and na != nb)) and not in_channel:
                issue("L-GROUP", f"{na} and {nb} are different groups or rails on adjacent rows; leave one empty row")
            col_names = {_plain(str(o.get("name"))) for o in col}
            pair_a = na[-1:] in ("P", "N") and na[:-1] + ("N" if na.endswith("P") else "P") in col_names
            pair_b = nb[-1:] in ("P", "N") and nb[:-1] + ("N" if nb.endswith("P") else "P") in col_names
            if (pair_a or pair_b) and not (pair_a and pair_b and na[:-1] == nb[:-1]):
                issue("L-GROUP", f"differential pair next to {na if pair_b else nb}; leave one empty row")


def _report(findings: list[dict], count: int, r) -> dict:
    errors = [f for f in findings if f["severity"] == "error"]
    return {"status": "clean" if not errors else "violations", "symbols": count, "errors": len(errors),
            "warnings": len(findings) - len(errors), "findings": findings, "profile": r.profile.identity()}


_CLONE_IGNORED = {"unique_id", "primitive_id", "index", "owner_index", "implementations"}


def _clone_view(primitives: list[dict]) -> list[dict]:
    """Primitives as the clone policy compares them: parameters may be added, pin names uppercased. An
    auto-positioned designator keeps that mode; its location is derived by Altium, so it is not compared
    (``clone_import.autopositioned_text_location_is_derived``)."""
    out = []
    for item in primitives:
        if item.get("kind") == "parameter": continue
        item = {k: v for k, v in item.items() if k not in _CLONE_IGNORED}
        if item.get("kind") == "designator" and item.get("autoposition") is True:
            item.pop("at_internal", None)
        if item.get("kind") == "pin": item["name"] = str(item.get("name", "")).upper()
        out.append(item)
    return out


def lint_clone(name: str, primitives: list[dict], source: list[dict] | None) -> list[dict]:
    """Exact library copies are judged only by the clone policy: unchanged from their source."""
    if source is None:
        return [{"symbol": name, "rule": "L-CLONE", "severity": "warning",
                 "message": "exact library copy: drawing rules not applied; source not supplied, unchanged-from-source not verified"}]
    if _clone_view(primitives) != _clone_view(source):
        return [{"symbol": name, "rule": "L-CLONE", "severity": "error",
                 "message": "exact library copy differs from its source beyond the permitted mutations"}]
    return []


_NET_TIE_TEXT = re.compile(r"net[\s_-]*tie", re.IGNORECASE)


def net_tie_symbol_findings(name: str, spec: dict) -> list[dict]:
    """L-NET-TIE: a symbol that is a net tie (designator prefix NT/NET, or "net tie" in its name or description)
    carries the component type Net Tie, so the board's DRC accepts the joint and the BOM rule is explicit; a symbol
    typed Net Tie has exactly two pins."""
    from .library_form import NET_TIE_KINDS
    kind = str(spec.get("component_kind") or "standard")
    primitives = spec.get("primitives") or []
    designators = [p for p in primitives if p.get("kind") == "designator"]
    prefix = re.sub(r"[?\d]+$", "", str(designators[0].get("value", ""))).upper() if designators else ""
    looks = prefix in ("NT", "NET") or bool(_NET_TIE_TEXT.search(f"{name} {spec.get('description') or ''}"))
    if looks and kind not in NET_TIE_KINDS:
        return [{"symbol": name, "rule": "L-NET-TIE", "severity": "error",
                 "message": f"looks like a net tie (prefix {prefix or '-'} / name / description) but the component type is "
                            f"{kind}; set component_kind net_tie (or net_tie_bom)"}]
    pins = {str(p.get("designator")) for p in primitives if p.get("kind") == "pin"}
    if kind in NET_TIE_KINDS and len(pins) < 2:
        return [{"symbol": name, "rule": "L-NET-TIE", "severity": "error",
                 "message": f"component type {kind} with {len(pins)} pin(s); a net tie joins two nets"}]
    return []


def lint_bundle(bundle: dict, profile: DrawingProfile | None = None, *, exact_clones: Iterable[str] | None = None,
                clone_sources: dict[str, list[dict]] | None = None) -> dict:
    """Lint every symbol of a library bundle (short or full form). Exact library copies (``exact_clones``, else
    the profile's ``clone_import.exact_clone_symbols``) get only the clone check against ``clone_sources``."""
    r = style.rules(profile)
    clones = set(exact_clones if exact_clones is not None else r.profile.get("clone_import.exact_clone_symbols", []))
    sources = clone_sources or {}
    from .library_form import expand
    full = expand(bundle)
    findings: list[dict] = []
    names = []
    for resource in full.get("resources", []):
        if resource.get("kind") != "symbol": continue
        names.append(resource["name"])
        primitives = resource.get("spec", {}).get("primitives", [])
        if resource["name"] in clones:
            findings.extend(lint_clone(resource["name"], primitives, sources.get(resource["name"])))
        else:
            spec = resource.get("spec", {})
            findings.extend(lint_symbol(resource["name"], primitives, r.profile,
                                        part_class=resource.get("class") or spec.get("class")))
        findings.extend(net_tie_symbol_findings(resource["name"], resource.get("spec", {})))
    report = _report(findings, len(names), r)
    report["exact_clones"] = sorted(clones & set(names))
    return report


def lint_managed_operations(operations: Iterable[dict], profile: DrawingProfile | None = None) -> dict:
    """Lint managed SchLib create/update operations (``managed_symbol``) before they are sent."""
    r = style.rules(profile)
    findings: list[dict] = []
    count = 0
    for op in operations:
        if op.get("action") == "delete": continue
        count += 1
        findings.extend(lint_symbol(op["name"], op.get("primitives", []), r.profile, part_class=op.get("class")))
    return _report(findings, count, r)


def format_findings(report: dict) -> list[str]:
    lines = [f"{f['symbol']}: {f['rule']} {f['message']}" for f in report["findings"]]
    profile = report.get("profile") or {}
    rules_used = f" [drawing profile {profile['name']} {profile['hash'][:12]}]" if profile else ""
    lines.append(f"{report['symbols']} symbol(s), {report['errors']} error(s), {report['warnings']} warning(s){rules_used}")
    return lines


def lint_library_bundle(bundle: dict, profile: DrawingProfile | None = None) -> tuple[dict, list[str]]:
    """``etch lint`` on a library bundle: symbols for a SchLib, the footprint drawing rules for a PcbLib."""
    if str(bundle.get("library_kind", "")).lower() == "pcblib":
        from .footprint_quality import format_footprint_findings, lint_footprint_bundle
        report = lint_footprint_bundle(bundle, profile)
        return report, format_footprint_findings(report)
    report = lint_bundle(bundle, profile)
    return report, format_findings(report)
