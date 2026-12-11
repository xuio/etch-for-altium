"""Board header as declared resources (IR-3, H167 item 1, H169 units, 1.9.0).

A ``Board`` subclass declares its header as class attributes, in this order, ``unit`` FIRST and required:

    class Bench1(Board):
        unit = "mm"                                   # "mm" | "mil"; the board's Altium unit (H169)
        outline = Outline.rect("40mm", "30mm")         # or Outline("0mm", "0mm", "40mm", "0mm", ...) x/y pairs
        holes = [Hole(("3mm", "3mm"), "3.2mm")]        # non-plated by default; plated=True
        stackup = Stackup(Copper("Top Layer", "35um"),
                          Dielectric("0.2mm", er="4.4", loss_tangent="0.02", type="prepreg"), ...)
        rules = [Rule("Clearance", "clearance", gap="0.15mm"), ...]
        net_classes = [NetClass("POWER_NETS", "VBUS", "GND")]
        diff_pairs = [DiffPair("USB_D", "USB_D_P", "USB_D_N")]

Typed forms. Every length is a string with a unit or a ``Length`` (U1 ``etch_lengths``: BARE_LENGTH,
FLOAT_QUANTITY, LENGTH_SYNTAX, LENGTH_UNIT_UNKNOWN, QUANTITY_PRECISION); the IR stores integer nm under ``*_nm``.
Ratios (``er``) are decimal strings stored as integer ppm. Rule constraints named in ``LENGTH_KEYS`` are
lengths; other constraints are ints, bools or enum strings (floats refused).

Rule scopes are query text with SUFFIXED lengths inside ``InRegion(...)``/``InRegionAbsolute(...)`` (H169);
the IR keeps that suffixed text only; the Altium encoding (bare mil, B21/B17FIX3) is etch's concern.

Stackup: Copper layers top to bottom, each but the last followed by the Dielectric below it. A Dielectric states
every value ``pcb.stackup.apply`` writes: height, ``er`` and ``loss_tangent`` (decimal strings, stored as integer
ppm) and ``type`` (one of ``DIELECTRIC_TYPES``); a missing one is HEADER_STACKUP_VALUE_MISSING naming the source
line, never a default. A ``plane_net`` Copper is an internal plane and cannot be the first or last layer. A Dielectric after
the last copper is refused (Altium's V7 layer stack reads a placeholder dielectric under the bottom layer, default
12.6mil er 4.8; that is not a declared resource and ``compare_applied`` reports it as ``ignored``).

Canonical IR (``header``): keys sorted by ``canonical_bytes``; holes sorted by (at, diameter); rules, net classes
and pairs sorted by name; lengths integer nm; ``unit`` kept so the splitter can write board-unit text (H169).

Equality with a board (``compare_applied``): a length is equal when both sides land on the same Altium coordinate
(``nm_to_coord``, +-1 coordinate = 2.54 nm for origin-offset rounding); only declared constraint keys are
compared (Altium adds defaults such as ``*_ohm``); undeclared applied rules (Altium defaults, schematic-generated)
are counted, not compared. Row status: ``equal``, ``differs``, ``differs (B21)`` (applied scope holds the same
numbers without units: Altium reads bare numbers as mil, SCOPE-MEANING), ``gap`` (declared kind etch cannot
write, see ``gaps``), ``ignored`` (applied placeholder, see Stackup).

Refusals (DesignError codes): HEADER_UNIT_MISSING (header items without ``unit``), HEADER_UNIT_LATE (``unit``
declared after another header item), HEADER_UNIT_INVALID (not mm|mil), HEADER_ITEM_INVALID (wrong type or
shape), HEADER_RULE_KIND_UNKNOWN (kind not in ``RULE_KINDS``), RULE_PRIORITY_INVALID (a written kind's priorities
are not 1..n, each once; n = its declared rules; with the source line). Kinds in ``RULE_KINDS_NO_WRITE`` compile and
are listed in ``header.gaps`` up front (register gaps; none since B14), so a plan cannot silently skip them.
"""
from __future__ import annotations

import re
from decimal import Decimal, InvalidOperation
from typing import Any

from ..etch_lengths import ALTIUM_UNITS, Length, LengthError, nm_to_coord, parse_length
from .core import DesignError, _caller_site

HEADER_ITEMS = ("unit", "outline", "holes", "stackup", "rules", "net_classes", "diff_pairs")

#: etch rule kind -> Altium TRuleKind (PcbRuleActions.cs kind table; these have a pcb.rules.apply write path).
RULE_KINDS = {
    "clearance": "eRule_Clearance", "width": "eRule_MaxMinWidth",
    "differential-pairs-routing": "eRule_DifferentialPairsRouting", "plane-connect": "eRule_PowerPlaneConnectStyle",
    "plane-clearance": "eRule_PowerPlaneClearance", "routing-via-style": "eRule_RoutingViaStyle",
    "polygon-connect": "eRule_PolygonConnectStyle", "vias-under-smd": "eRule_ViasUnderSMD",
    "component-clearance": "eRule_ComponentClearance", "hole-to-hole-clearance": "eRule_HoleToHoleClearance",
    "max-min-hole-size": "eRule_MaxMinHoleSize", "silk-to-silk-clearance": "eRule_SilkToSilkClearance",
    "silk-to-solder-mask-clearance": "eRule_SilkToSolderMaskClearance",
    "minimum-solder-mask-sliver": "eRule_MinimumSolderMaskSliver", "max-min-height": "eRule_MaxMinHeight",
    "board-outline-clearance": "eRule_BoardOutlineClearance",
}
#: declared kinds etch cannot write yet (register gap id); compiled, then listed in header.gaps. Empty since B14.
RULE_KINDS_NO_WRITE: dict[str, tuple[str, str]] = {}

LENGTH_KEYS = {
    "clearance": {"gap"}, "plane-clearance": {"gap"}, "hole-to-hole-clearance": {"gap"},
    "component-clearance": {"gap", "horizontal_gap", "vertical_gap"}, "silk-to-silk-clearance": {"gap"},
    "silk-to-solder-mask-clearance": {"gap"}, "board-outline-clearance": {"gap"},
    "minimum-solder-mask-sliver": {"min_sliver"},
    "width": {"min", "preferred", "max"}, "max-min-height": {"min", "preferred", "max"},
    "max-min-hole-size": {"min", "max"},
    "differential-pairs-routing": {"min_width", "preferred_width", "max_width", "min_gap", "preferred_gap",
                                   "max_gap", "max_uncoupled"},
    "plane-connect": {"expansion", "air_gap", "relief_width"}, "polygon-connect": {"air_gap", "relief_width"},
    "routing-via-style": {"min_diameter", "preferred_diameter", "max_diameter", "min_hole", "preferred_hole",
                          "max_hole"},
}

_REGION = re.compile(r"\b(InRegion|InRegionAbsolute)\(([^()]*)\)")


def _bad(msg: str, code: str = "HEADER_ITEM_INVALID") -> DesignError:
    return DesignError(code, msg)


def _nm(value: Any, what: str) -> int:
    try:
        return parse_length(value, what)
    except LengthError as e:
        raise DesignError(e.code, str(e)) from None


def _ppm(value: Any, what: str) -> int:
    if isinstance(value, float):
        raise DesignError("FLOAT_QUANTITY", f"{what}: float {value!r}; give a decimal string such as '4.4'")
    try:
        d = Decimal(value) * 1_000_000 if isinstance(value, (str, int)) and not isinstance(value, bool) else None
    except InvalidOperation:
        d = None
    if d is None or d != d.to_integral_value():
        raise _bad(f"{what}: {value!r} is not a decimal string with at most 6 decimals")
    return int(d)


class Outline:
    """Closed board outline of straight edges; vertices as typed (x, y) pairs, counter-clockwise or not."""

    def __init__(self, *xy: Any):
        if len(xy) % 2 or len(xy) < 6:
            raise _bad(f"Outline needs at least 3 (x, y) pairs, got {len(xy)} values")
        self.vertices = [(_nm(xy[i], "outline x"), _nm(xy[i + 1], "outline y")) for i in range(0, len(xy), 2)]

    @classmethod
    def rect(cls, width: Any, height: Any, at: tuple[Any, Any] = ("0mm", "0mm")) -> "Outline":
        x, y = _nm(at[0], "outline at x"), _nm(at[1], "outline at y")
        w, h = _nm(width, "outline width"), _nm(height, "outline height")
        return cls(*(Length(v) for v in (x, y, x + w, y, x + w, y + h, x, y + h)))

    def ir(self) -> dict[str, Any]:
        return {"kind": "polygon", "vertices_nm": [list(v) for v in self.vertices]}


class Hole:
    def __init__(self, at: tuple[Any, Any], diameter: Any, *, plated: bool = False):
        if not isinstance(at, tuple) or len(at) != 2 or not isinstance(plated, bool):
            raise _bad(f"Hole needs at=(x, y) and plated=bool, got {at!r}, {plated!r}")
        self.at = (_nm(at[0], "hole x"), _nm(at[1], "hole y"))
        self.diameter = _nm(diameter, "hole diameter")
        self.plated = plated


def _hole_ir(h: Hole, plated: bool) -> dict[str, Any]:
    return {"at_nm": list(h.at), "diameter_nm": h.diameter, "plated": plated}


class Copper:
    def __init__(self, name: str, thickness: Any, *, plane_net: str | None = None):
        if not isinstance(name, str) or not name or (plane_net is not None and not isinstance(plane_net, str)):
            raise _bad(f"Copper needs a name and an optional plane_net name, got {name!r}, {plane_net!r}")
        self.name, self.thickness, self.plane_net = name, _nm(thickness, f"{name} thickness"), plane_net
        self.site = _caller_site()


#: Dielectric ``type`` names in the IR, in the order of Altium's PCB.TDielectricType (the board-setup emitter writes
#: the ordinal: none 0 = eNoDielectric, core 1, prepreg 2, surface-material 3, film 4; read from the SDK metadata).
DIELECTRIC_TYPES = ("none", "core", "prepreg", "surface-material", "film")


class Dielectric:
    def __init__(self, height: Any, *, er: Any, loss_tangent: Any = None, type: Any = None,  # noqa: A002
                 material: str = "FR-4"):
        file, line = _caller_site()
        missing = [name for name, value in (("loss_tangent", loss_tangent), ("type", type)) if value is None]
        if missing:
            message = (f"Dielectric {height!r}: {' and '.join(missing)} not given; pcb.stackup.apply writes it, so the "
                       "source states it (no default)")
            raise DesignError("HEADER_STACKUP_VALUE_MISSING", message,
                              [{"code": "HEADER_STACKUP_VALUE_MISSING", "message": message, "source": f"{file}:{line}"}])
        if type not in DIELECTRIC_TYPES:
            raise _bad(f"Dielectric {height!r}: type {type!r} is not one of {list(DIELECTRIC_TYPES)}")
        self.height, self.er, self.material = _nm(height, "dielectric height"), _ppm(er, "dielectric er"), material
        self.loss_tangent, self.type = _ppm(loss_tangent, "dielectric loss_tangent"), type
        if self.loss_tangent > 1_000_000:
            raise _bad(f"Dielectric {height!r}: loss_tangent {loss_tangent!r} is not in [0, 1]")


class Stackup:
    """Copper layers top to bottom, each optionally followed by the Dielectric below it."""

    def __init__(self, *items: Any):
        self.layers: list[dict[str, Any]] = []
        self.plane_sites: dict[str, tuple[str, int]] = {}
        for it in items:
            if isinstance(it, Copper):
                if it.plane_net:
                    self.plane_sites[it.name] = it.site
                self.layers.append({"name": it.name, "role": "internal-plane" if it.plane_net else "signal",
                                    "copper_thickness_nm": it.thickness, "plane_net": it.plane_net,
                                    "dielectric": None})
            elif isinstance(it, Dielectric) and self.layers and self.layers[-1]["dielectric"] is None:
                self.layers[-1]["dielectric"] = {"height_nm": it.height, "dielectric_constant_ppm": it.er,
                                                 "loss_tangent_ppm": it.loss_tangent, "type": it.type,
                                                 "material": it.material}
            else:
                raise _bad(f"Stackup takes Copper, each optionally followed by one Dielectric; got {it!r}")
        if not self.layers:
            raise _bad("Stackup needs at least one Copper layer")
        outer = [L["name"] for L in (self.layers[0], self.layers[-1]) if L["role"] == "internal-plane"]
        if outer:
            raise _bad(f"Stackup: internal plane {outer[0]!r} cannot be the first or last copper layer")
        if self.layers[-1]["dielectric"] is not None:
            raise _bad(f"Stackup: a Dielectric after the last copper layer {self.layers[-1]['name']!r} is not a stackup "
                       "dielectric (solder mask/coating); drop it")


class Rule:
    def __init__(self, name: str, kind: str, *, scope1: str = "All", scope2: str = "All", priority: int = 1,
                 enabled: bool = True, **constraints: Any):
        if kind not in RULE_KINDS and kind not in RULE_KINDS_NO_WRITE:
            raise _bad(f"rule {name!r}: kind {kind!r} is not one of {sorted(RULE_KINDS)}", "HEADER_RULE_KIND_UNKNOWN")
        if not isinstance(name, str) or not name or isinstance(priority, bool) or not isinstance(priority, int):
            raise _bad(f"rule needs a name and an int priority, got {name!r}, {priority!r}")
        self.name, self.kind, self.priority, self.enabled = name, kind, priority, bool(enabled)
        self.scopes = (scope1, scope2)
        self.site = _caller_site()
        self.constraints: dict[str, Any] = {}
        for k, v in constraints.items():
            if k in LENGTH_KEYS.get(kind, ()):
                self.constraints[f"{k}_nm"] = _nm(v, f"rule {name} {k}")
            elif isinstance(v, float):
                raise DesignError("FLOAT_QUANTITY", f"rule {name} {k}: float {v!r} is not allowed")
            elif isinstance(v, (bool, int, str)):
                self.constraints[k] = v
            else:
                raise _bad(f"rule {name} {k}: {v!r} is not an int, bool, enum string or length")


def scope_checked(text: Any, what: str) -> str:
    """Scope text kept as written; every InRegion length must carry a unit (ruling 16:19: no Altium encoding in IR)."""
    if not isinstance(text, str) or not text.strip():
        raise _bad(f"{what}: scope must be non-empty query text")

    def one(m: re.Match[str]) -> str:
        args = [a.strip() for a in m.group(2).split(",")]
        try:
            for a in args:
                parse_length(a, what)
        except LengthError as e:
            raise DesignError(e.code, f"{what}: {m.group(0)}: {e}") from None
        return m.group(0)

    _REGION.sub(one, text)
    return text


class NetClass:
    def __init__(self, name: str, *nets: str):
        if not name or not nets or not all(isinstance(n, str) and n for n in nets):
            raise _bad(f"NetClass needs a name and net names, got {name!r}, {nets!r}")
        self.name, self.nets = name, sorted(set(nets))
        self.site = _caller_site()


class DiffPair:
    def __init__(self, name: str, positive: str, negative: str):
        if not all(isinstance(x, str) and x for x in (name, positive, negative)) or positive == negative:
            raise _bad(f"DiffPair needs a name and two different net names, got {name!r}, {positive!r}, {negative!r}")
        self.name, self.positive, self.negative = name, positive, negative
        self.site = _caller_site()


def declared_items(board_cls: type) -> list[str]:
    """Header item names in declaration order, from the most-derived class that declares any."""
    for cls in board_cls.__mro__:
        names = [k for k in vars(cls) if k in HEADER_ITEMS]
        if names:
            return names
    return []


def compile_header(board: Any, net_names: set[str] | None = None) -> dict[str, Any] | None:
    """Typed header -> canonical IR dict (None when the board declares no header items)."""
    order = declared_items(type(board))
    if not order:
        return None
    if "unit" not in order:
        raise _bad(f"{type(board).__name__}: header items {order} need 'unit' first (mm or mil)", "HEADER_UNIT_MISSING")
    if order[0] != "unit":
        raise _bad(f"{type(board).__name__}: 'unit' must be the first header item, found after {order[0]!r}",
                   "HEADER_UNIT_LATE")
    unit = getattr(board, "unit")
    if unit not in ALTIUM_UNITS:
        raise _bad(f"unit {unit!r} is not one of {list(ALTIUM_UNITS)}", "HEADER_UNIT_INVALID")
    ir: dict[str, Any] = {"unit": unit, "gaps": []}
    outline = getattr(board, "outline", None)
    if outline is not None:
        if not isinstance(outline, Outline):
            raise _bad("outline must be an Outline")
        ir["outline"] = outline.ir()
    holes = getattr(board, "holes", None) or []
    if not all(isinstance(h, Hole) for h in holes):
        raise _bad("holes must be a list of Hole")
    ir["holes"] = sorted((_hole_ir(h, h.plated) for h in holes),
                         key=lambda h: (h["at_nm"], h["diameter_nm"]))
    stackup = getattr(board, "stackup", None)
    if stackup is not None:
        if not isinstance(stackup, Stackup):
            raise _bad("stackup must be a Stackup")
        ir["stackup"] = {"layers": stackup.layers}
    rules = getattr(board, "rules", None) or []
    if not all(isinstance(r, Rule) for r in rules) or len({r.name for r in rules}) != len(rules):
        raise _bad("rules must be a list of Rule with unique names")
    _check_priorities(rules)
    out = []
    for r in sorted(rules, key=lambda r: r.name):
        row = {"name": r.name, "kind": r.kind, "priority": r.priority, "enabled": r.enabled,
               "constraints": r.constraints}
        for i, s in enumerate(r.scopes, 1):
            row[f"scope{i}"] = _scope_encodable(scope_checked(s, f"rule {r.name} scope{i}"), unit,
                                                f"rule {r.name} scope{i}", r.site)
        if r.kind in RULE_KINDS_NO_WRITE:
            gap, altium = RULE_KINDS_NO_WRITE[r.kind]
            row["altium_kind"] = altium
            ir["gaps"].append({"register": gap, "address": f"header.rules.{r.name}", "kind": r.kind,
                               "reason": "no pcb.rules.apply write path (RULE_KIND_UNSUPPORTED)"})
        else:
            row["altium_kind"] = RULE_KINDS[r.kind]
        out.append(row)
    ir["rules"] = out
    classes = getattr(board, "net_classes", None) or []
    pairs = getattr(board, "diff_pairs", None) or []
    if not all(isinstance(c, NetClass) for c in classes) or not all(isinstance(p, DiffPair) for p in pairs):
        raise _bad("net_classes must be NetClass objects and diff_pairs DiffPair objects")
    ir["net_classes"] = [{"name": c.name, "nets": c.nets} for c in sorted(classes, key=lambda c: c.name)]
    ir["diff_pairs"] = [{"name": p.name, "positive": p.positive, "negative": p.negative}
                        for p in sorted(pairs, key=lambda p: p.name)]
    if net_names is not None:
        _check_net_names(rules, classes, pairs, stackup, net_names)
    return ir


_SCOPE_NET = re.compile(r"\bInNet\s*\(\s*'([^']*)'\s*\)")


def _check_net_names(rules: list[Rule], classes: list[NetClass], pairs: list[DiffPair], stackup: Any,
                     net_names: set[str]) -> None:
    """HEADER_NET_UNKNOWN, one finding with the source line per header item that names a net the compiled netlist
    does not have (rule scope ``InNet``, net class member, diff pair net, plane net)."""
    used: list[tuple[str, list[str], tuple[str, int]]] = []
    for r in rules:
        used.append((f"rule {r.name}", [n for s in r.scopes for n in _SCOPE_NET.findall(str(s))], r.site))
    used += [(f"net class {c.name}", list(c.nets), c.site) for c in classes]
    used += [(f"diff pair {p.name}", [p.positive, p.negative], p.site) for p in pairs]
    if stackup is not None:
        used += [(f"stackup layer {L['name']}", [L["plane_net"]], stackup.plane_sites.get(L["name"], ("?", 0)))
                 for L in stackup.layers if L["plane_net"]]
    findings = []
    for what, nets, site in used:
        missing = sorted({n for n in nets if n not in net_names})
        if missing:
            findings.append({"code": "HEADER_NET_UNKNOWN", "source": f"{site[0]}:{site[1]}",
                             "message": f"{what} names nets the design does not have: {missing}"})
    if findings:
        raise DesignError("HEADER_NET_UNKNOWN", "header names nets the design does not have", findings)


def _check_priorities(rules: list[Rule]) -> None:
    """RULE_PRIORITY_INVALID with the source line: per written kind the priorities run 1..n (n = the rules of that
    kind this source declares; ``etch board apply`` removes the board's other rules of a declared kind), each once."""
    counts: dict[str, int] = {}
    for r in rules:
        if r.kind not in RULE_KINDS_NO_WRITE:
            counts[r.kind] = counts.get(r.kind, 0) + 1
    taken: dict[tuple[str, int], str] = {}
    for r in rules:
        if r.kind in RULE_KINDS_NO_WRITE:
            continue
        n = counts[r.kind]
        message = None
        if not 1 <= r.priority <= n:
            message = f"rule {r.name}: priority {r.priority} is outside 1..{n} (the source declares {n} {r.kind} rules)"
        elif (r.kind, r.priority) in taken:
            message = f"rule {r.name}: priority {r.priority} is already given to {taken[(r.kind, r.priority)]} ({r.kind})"
        if message:
            raise DesignError("RULE_PRIORITY_INVALID", message,
                              [{"code": "RULE_PRIORITY_INVALID", "message": message, "source": f"{r.site[0]}:{r.site[1]}"}])
        taken[(r.kind, r.priority)] = r.name


def _same_len(a: Any, b: Any) -> bool:
    return isinstance(a, int) and isinstance(b, int) and abs(nm_to_coord(a) - nm_to_coord(b)) <= 1


def _scope_encodable(text: str, unit: str, what: str, site: tuple[str, int]) -> str:
    """``text`` when the scope normalizer gives it an Altium encoding (SCOPE-EMIT1); RULE_SCOPE_INVALID with the
    source line otherwise (e.g. a sub-nm length outside InRegion), so the board-setup emitter never meets one."""
    from ..design_plan import _normalize_rule_scope
    if _normalize_rule_scope(text, unit) is None:
        message = f"{what}: {text!r} has no Altium encoding (sub-nm or out-of-range length, or an unknown unit)"
        raise DesignError("RULE_SCOPE_INVALID", message,
                          [{"code": "RULE_SCOPE_INVALID", "message": message, "source": f"{site[0]}:{site[1]}"}])
    return text


def _bare_scope(text: str, unit: str) -> str:
    """Scope text with the board-unit suffix dropped inside InRegion (how B17FIX2 stored it, B21)."""
    return _REGION.sub(lambda m: f"{m.group(1)}(" + ", ".join(
        re.sub(rf"(?<=\d){unit}$", "", a.strip()) for a in m.group(2).split(",")) + ")", text)


def _stored_scope_equal(declared: str, applied: Any, unit: str) -> bool:
    """Declared (suffixed) scope equals the applied scope in Altium's stored form (bare = mil, H171)."""
    from ..design_plan import _normalize_rule_scope
    if not isinstance(applied, str):
        return False
    mine = _normalize_rule_scope(declared, unit)
    return mine is not None and mine == _normalize_rule_scope(applied, unit)


def compare_applied(header: dict[str, Any], applied: dict[str, Any]) -> dict[str, Any]:
    """Compiled header vs an applied-header readback -> {"rows": [[item, status, detail]], "counts", "undeclared"}."""
    rows: list[list[str]] = []

    def add(item: str, ok: bool, detail: str = "", status: str | None = None) -> None:
        rows.append([item, status or ("equal" if ok else "differs"), detail])

    add("unit", header["unit"] == applied.get("unit"), f"{header['unit']} vs {applied.get('unit')}")
    if "outline" in header:
        mine, theirs = header["outline"]["vertices_nm"], applied.get("outline") or []
        add("outline", len(mine) == len(theirs) and all(
            _same_len(a, b) for p, q in zip(mine, theirs) for a, b in zip(p, q)), f"{len(mine)} vs {len(theirs)} vertices")
    theirs = applied.get("cutouts") or []
    add("holes", len(header["holes"]) == len(theirs) and all(
        _same_len(h["diameter_nm"], c.get("diameter_nm")) and all(_same_len(a, b) for a, b in zip(h["at_nm"], c.get("at_nm", [])))
        for h, c in zip(header["holes"], sorted(theirs, key=lambda c: (c.get("at_nm"), c.get("diameter_nm"))))),
        f"{len(header['holes'])} vs {len(theirs)}")
    layers = {L["name"]: L for L in applied.get("stackup") or []}
    for L in (header.get("stackup") or {}).get("layers", []):
        A = layers.get(L["name"])
        if A is None:
            add(f"stackup.{L['name']}", False, "layer not on the board")
            continue
        bad = [k for k in ("role", "plane_net") if L[k] != A.get(k)]
        bad += [] if _same_len(L["copper_thickness_nm"], A.get("copper_thickness_nm")) else ["copper_thickness_nm"]
        d, ad = L["dielectric"], A.get("dielectric")
        if d is None and ad is not None:
            add(f"stackup.{L['name']}.dielectric", True, "applied V7 placeholder below the last copper", "ignored")
        elif d is not None:
            bad += [f"dielectric.{k}" for k in ("height_nm", "dielectric_constant_ppm", "material")
                    if ad is None or not (_same_len(d[k], ad.get(k)) if k == "height_nm" else d[k] == ad.get(k))]
        add(f"stackup.{L['name']}", not bad, ", ".join(bad))
    by_name = {r["name"]: r for r in applied.get("rules") or []}
    for r in header["rules"]:
        A, item = by_name.get(r["name"]), f"rules.{r['name']}"
        if r["kind"] in RULE_KINDS_NO_WRITE:
            add(item, False, RULE_KINDS_NO_WRITE[r["kind"]][0], "gap")
            continue
        if A is None:
            add(item, False, "rule not on the board")
            continue
        bad = [k for k in ("priority", "enabled") if r[k] != A.get(k)]
        bad += [] if r["altium_kind"] == A.get("rule_kind") else ["kind"]
        for k, v in r["constraints"].items():
            if not (_same_len(v, A["constraints"].get(k)) if k.endswith("_nm") else v == A["constraints"].get(k)):
                bad.append(k)
        b21 = []
        for k in ("scope1", "scope2"):
            if r[k] != A.get(k) and not _stored_scope_equal(r[k], A.get(k), header["unit"]):
                (b21 if _bare_scope(r[k], header["unit"]) == A.get(k) else bad).append(k)
        if b21 and not bad:
            add(item, False, f"{'/'.join(b21)} stored without units", "differs (B21)")
        else:
            add(item, not bad, ", ".join(bad + b21))
    mine_c = {c["name"]: c["nets"] for c in header["net_classes"]}
    theirs_c = {c["name"]: sorted(c.get("nets", [])) for c in applied.get("net_classes") or []}
    add("net_classes", mine_c == theirs_c, f"{len(mine_c)} vs {len(theirs_c)} user classes")
    theirs_p = {p["name"]: (p["positive"], p["negative"]) for p in applied.get("diff_pairs") or []}
    for p in header["diff_pairs"]:
        add(f"diff_pairs.{p['name']}", theirs_p.get(p["name"]) == (p["positive"], p["negative"]))
    counts: dict[str, int] = {}
    for _, status, _ in rows:
        counts[status] = counts.get(status, 0) + 1
    declared = {r["name"] for r in header["rules"]}
    return {"rows": rows, "counts": counts, "undeclared_rules": sorted(set(by_name) - declared)}
