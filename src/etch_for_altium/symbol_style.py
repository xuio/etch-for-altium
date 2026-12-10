"""Schematic symbols drawn by construction (docs/SYMBOL-STYLE.md).

Callers describe *what* a symbol has (pins with roles, grouped by function); this module decides *where*
everything goes: pin side, order, spacing and length, the body size, colours, stroke widths and the
designator/comment anchors. The result is a neutral symbol model that the emitters turn into a library
bundle resource (``to_bundle_resource``) or a Symbol IR document's geometry (``to_symbol_ir_geometry``).
A spec that cannot satisfy a rule raises :class:`SymbolStyleError`; nothing is silently bent.
"""

from __future__ import annotations

from dataclasses import dataclass, field
import math
import re
from typing import Any

from . import drawing_profile
from .drawing_profile import DrawingProfile

ROLES = ("supply", "ground", "input", "output", "bidirectional", "passive", "unused")
ELECTRICAL = {"supply": "power", "ground": "power", "input": "input", "output": "output",
              "bidirectional": "bidirectional", "passive": "passive", "unused": "passive"}
JUSTIFY = {"bottom-left": "Bottom Left", "bottom-center": "Bottom Center",
           "top-left": "Top Left", "top-center": "Top Center"}
UNUSED_CLASS = re.compile(r"^(NC|DNU|RFU|TEST)(?![A-Z])")
ORDERS = ("physical", "functional", "opposite-edge")


def _profile(profile: DrawingProfile | None = None) -> DrawingProfile:
    return profile or drawing_profile.active()


class Rules:
    """The symbol numbers of one drawing profile (``docs/DRAWING-PROFILE.md``, section ``symbol``)."""

    def __init__(self, profile: DrawingProfile | None = None):
        p = self.profile = _profile(profile)
        s = p.get("symbol")
        self.grid = int(s["grid_mil"])
        lengths = s["pin_length_mil"]
        self.boxed_length, self.dense_length, self.glyph_length = (int(lengths["boxed_symbol"]), int(lengths["dense_ic"]),
                                                                   int(lengths["direct_glyph"]))
        self.allowed_lengths = tuple(int(v) for v in lengths["allowed"])
        colors = s["colors"]
        self.body_line, self.body_fill, self.glyph, self.pin_color = (colors["boxed_body_border"], colors["body_area"],
                                                                      colors["graphic"], colors["pin"])
        self.designator_color, self.parameter_color = colors["designator"], colors["parameter"]
        self.body_stroke, self.glyph_stroke = colors["boxed_body_line_width"], s["direct_glyph"]["stroke"]
        font = s["font"]
        self.font_family, self.font_size, self.large_font_size = font["family"], int(font["size_pt"]), int(font["large_device_size_pt"])
        body = s["body"]
        self.char_mil, self.name_margin = int(body["char_width_mil"]), int(body["name_margin_mil"])
        self.center_gap, self.one_side_gap = int(body["opposing_label_gap_mil"]), int(body["one_edge_label_gap_mil"])
        self.max_width = int(body["maximum_width_mil"])  # no global minimum: the body follows from the pin names
        self.reviewed_minimums = dict(body.get("reviewed_unit_minimums_mil") or {})
        env = s["envelope"]
        self.max_height, self.fit_height = int(env["maximum_body_height_mil"]), int(env["fit_height_target_mil"])
        self.max_terminal_width = int(env["maximum_terminal_width_mil"])
        self.height_exceptions = dict(env.get("interface_atomic_height_exceptions") or {})
        place = s["pin_placement"]
        self.last_ground = re.compile(r"^(" + "|".join(map(re.escape, place["last_ground_names"])) + r")\b")
        self.balance_single_rail = (place["power_only_unit"]["positive_supply_only_unit"].startswith("balance"),
                                    place["power_only_unit"]["ground_only_unit"].startswith("balance"))
        self.unused_separate = bool(s["grouping"]["unused_pin_classes_have_separate_contiguous_groups"])
        nc = s["pin_semantics"]["nc_pins"]
        self.nc_name, self.nc_electrical, self.nc_visible = re.compile(nc["name_regex"]), nc["electrical_type"], bool(nc["visible"])
        boot = s["pin_semantics"].get("bootstrap_pins") or {}
        self.bootstrap_role = str(boot.get("role", "supply"))
        self.bootstrap_name = re.compile(boot["name_regex"]) if boot.get("name_regex") else None
        self.bootstrap_power_name = re.compile(boot["power_or_passive_name_regex"]) if boot.get("power_or_passive_name_regex") else None
        self.regulator_channel_groups = dict(p.get("part_data.regulator_channel_groups", {}) or {})
        prefixes = s["designator_prefixes"]
        self.connector_prefixes = tuple(prefixes["connector_prefixes"])
        self.legacy_connector_prefixes = tuple(p for p in prefixes.get("legacy_connector_prefixes") or ()
                                               if p not in self.connector_prefixes)
        self.class_prefixes = {str(k): str(v) for k, v in (prefixes.get("by_class") or {}).items()}
        if self.connector_prefixes: self.class_prefixes["connector"] = self.connector_prefixes[0]
        self.approved_prefixes = frozenset(prefixes.get("approved") or ())
        self.legacy_class_prefixes = {str(k): tuple(v) for k, v in (prefixes.get("legacy_by_class") or {}).items()}
        self.active_low_suffixes = tuple(s["pin_names"]["active_low_suffixes_forbidden"])
        self.offset = int(s["designator"]["anchor_offset_mil"])
        self.auto_position = bool(s["designator"]["auto_position"])
        self.io_number_margin = int(s["pin_numbers"]["io_side_margin_mil"])
        dense = s["dense_ic"]
        self.dense_prefixes = tuple(dense["prefixes"])
        self.dense_above = int(dense["numeric_designator_above"])
        self.ball = re.compile(dense["ball_designator_regex"])
        self.ball_min = int(dense["ball_designator_min_chars"])
        self.dense_excluded = set(dense.get("excluded_designators") or [])
        self.glyph_allowlist = tuple(s["direct_glyph"]["allowlist"])
        conn = s["connectors"]
        self.connector_orders, self.connector_overrides = dict(conn["order_by_class"]), dict(conn.get("part_overrides") or {})
        self.unclassified_order = conn["unclassified_order"]

    def connector_order(self, symbol: str, connector_class: str | None) -> str:
        """``physical``, ``functional`` or ``opposite-edge``: the spec's class, else the profile's per-part override,
        else the default."""
        chosen = connector_class or self.connector_overrides.get(symbol)
        if chosen is None: return self.unclassified_order
        if chosen in ORDERS: return chosen
        if chosen not in self.connector_orders:
            raise SymbolStyleError(f"{symbol}: connector class {chosen!r} is not in the profile "
                                   f"({', '.join(sorted(self.connector_orders))})")
        return self.connector_orders[chosen]

    def is_connector_prefix(self, prefix: str) -> bool:
        """A connector by its designator prefix: the profile's connector prefixes plus the legacy ones it still
        recognizes (an existing library keeps its prefix; the lint warns, etch never renames it)."""
        return prefix in self.connector_prefixes or prefix in self.legacy_connector_prefixes

    def prefix_class(self, prefix: str) -> str | None:
        """The part class a designator prefix names without doubt: a connector prefix, a class's own prefix, or a
        legacy prefix that is not also an approved prefix of another class (``QZ`` is a crystal, ``D`` may be a
        diode or an LED and gives None)."""
        if self.is_connector_prefix(prefix): return "connector"
        own = {_FAMILY.get(c, c) for c, p in self.class_prefixes.items() if p == prefix}
        if not own and prefix not in self.approved_prefixes:
            own = {_FAMILY.get(c, c) for c, legacy in self.legacy_class_prefixes.items() if prefix in legacy}
        return own.pop() if len(own) == 1 else None

    def prefix_finding(self, part_class: str | None, prefix: str) -> str | None:
        """The warning text when a part of ``part_class`` carries another prefix than the profile's, else None."""
        if not part_class: return None
        cls = part_class.strip().lower().replace("_", "-")
        if cls == "connector":
            if prefix in self.connector_prefixes or not self.connector_prefixes: return None
            return (f"connector prefix {prefix or '-'} is not {'/'.join(self.connector_prefixes)} "
                    "(symbol.designator_prefixes.connector_prefixes)")
        want = self.class_prefixes.get(cls)
        if want is None or prefix == want: return None
        return f"{cls} prefix {prefix or '-'} is not {want} (symbol.designator_prefixes.by_class.{cls})"

    def regulator_channels(self, symbol: str) -> re.Pattern | None:
        """Channel-pin pattern of a regulator named in ``part_data.regulator_channel_groups`` (key = the symbol name or
        one of its ``-``/``_`` tokens, e.g. ``RK806`` for ``U-RK806-1``). The value names the channel families: a list,
        ``{"channels": [...]}``, or text whose upper-case words are the families ("preserve source BUCK/PLDO/NLDO
        groups"). A channel pin is a family name plus its number (PLDO1, NLDO_4)."""
        for key, value in self.regulator_channel_groups.items():
            if not (key.upper() == symbol.upper() or re.search(rf"(^|[-_]){re.escape(key)}($|[-_])", symbol, re.I)):
                continue
            if isinstance(value, dict): families = value.get("channels") or []
            elif isinstance(value, list): families = value
            else: families = re.findall(r"\b[A-Z][A-Z0-9]*[A-Z]\b", str(value))
            families = [str(f).upper() for f in families] or ["BUCK", "DCDC", "LDO", "PLDO", "NLDO"]
            return re.compile(r"^(" + "|".join(map(re.escape, families)) + r")_?\d+$")
        return None

    def reviewed_minimum(self, symbol: str, part: int) -> int:
        value = self.profile.exception_value(f"{symbol}:{part}", "symbol.body.minimum_width_mil")
        return int(value if value is not None else self.reviewed_minimums.get(f"{symbol}:{part}", 0))

    def height_exception(self, symbol: str, part: int) -> str | None:
        found = self.profile.exceptions_for(f"{symbol}:{part}", "symbol.envelope.fit_height_target_mil")
        if found: return found[-1]["reason"]
        return self.height_exceptions.get(f"{symbol}:{part}")


_FAMILY = {"oscillator": "crystal"}  # one prefix (Y) for both; the lint reports the crystal key


def rules(profile: DrawingProfile | None = None) -> Rules:
    p = _profile(profile)
    cached = _RULES.get(p.hash)
    if cached is None:
        cached = _RULES[p.hash] = Rules(p)
    return cached


_RULES: dict[str, Rules] = {}


def __getattr__(name: str):
    """Old module constants (``GRID``, ``BODY_FILL`` ...) read from the active profile."""
    legacy = {"GRID": "grid", "BODY_LINE": "body_line", "BODY_FILL": "body_fill", "GLYPH": "glyph", "PIN_COLOR": "pin_color",
              "DESIGNATOR_COLOR": "designator_color", "GLYPH_STROKE": "glyph_stroke", "BODY_STROKE": "body_stroke",
              "MAX_WIDTH": "max_width", "MAX_HEIGHT": "fit_height", "CONNECTOR_PREFIXES": "connector_prefixes",
              "LAST_GROUND": "last_ground"}
    if name in legacy: return getattr(rules(), legacy[name])
    if name == "FONT": return (rules().font_family, rules().font_size)
    raise AttributeError(name)


class SymbolStyleError(ValueError):
    """A symbol spec that the style rules cannot draw."""


@dataclass
class Pin:
    designator: str
    name: str
    role: str
    electrical: str | None = None
    original_name: str | None = None
    pair: str | None = None
    polarity: str | None = None
    active_low: bool = False
    extra: dict = field(default_factory=dict)


@dataclass
class Group:
    name: str
    pins: list[Pin]
    side: str | None = None


@dataclass
class Part:
    name: str
    groups: list[Group]
    kind: str = "signal"  # "signal" or "power" (power-only unit)
    atomic_height_exception: str | None = None
    # Sequential parts give every group its own rows across both edges (top-to-bottom block order, e.g. DDR
    # clock/special/address/data). Parts with a differential pair and power units are always sequential, so a
    # pair or a rail never shares a row with another group on the opposite edge.
    sequential: bool = False


def text_width(name: str, profile: DrawingProfile | None = None) -> int:
    """Estimated rendered width (mil) of a pin name; overbar markers take no room."""
    return len(name.replace("\\", "")) * rules(profile).char_mil


def body_width(left: list[str], right: list[str], profile: DrawingProfile | None = None) -> int:
    """Smallest grid body width that fits the left and right pin names (docs/DRAWING-PROFILE.md, symbol.body)."""
    r = rules(profile)
    wl = max((text_width(n, profile) for n in left), default=0)
    wr = max((text_width(n, profile) for n in right), default=0)
    if left and right: need = 2 * r.name_margin + wl + wr + r.center_gap
    else: need = r.name_margin + max(wl, wr) + r.one_side_gap
    return math.ceil(need / r.grid) * r.grid


def overbar(name: str) -> str:
    return "".join(ch + "\\" for ch in name)


def is_dense(prefix: str, designators: list[str], profile: DrawingProfile | None = None) -> bool:
    """A dense (large) IC: a ``U`` part with a numeric pin above 199 or a ball designator of 3+ characters."""
    r = rules(profile)
    if prefix not in r.dense_prefixes: return False
    for d in designators:
        if d in r.dense_excluded: continue
        if d.isdigit():
            if int(d) > r.dense_above: return True
        elif r.ball.match(d) and len(d) >= r.ball_min:
            return True
    return False


def dense_pin_length(prefix: str, designators: list[str], profile: DrawingProfile | None = None) -> int:
    """The large/dense-IC pin length for a dense part (:func:`is_dense`), else the boxed length."""
    r = rules(profile)
    return r.dense_length if is_dense(prefix, designators, profile) else r.boxed_length


def text_font(prefix: str, designators: list[str], profile: DrawingProfile | None = None) -> tuple[str, int]:
    """(family, size pt) of the designator and comment: the large-device size for dense parts."""
    r = rules(profile)
    return r.font_family, (r.large_font_size if is_dense(prefix, designators, profile) else r.font_size)


def unused_class(name: str) -> str | None:
    match = UNUSED_CLASS.match(name.replace("\\", "").upper())
    return match.group(1) if match else None


def designator_key(designator: str) -> tuple:
    """Natural order of pin designators: 1 < 2 < 10, A1 < A2 < B1."""
    parts = re.findall(r"\d+|\D+", str(designator))
    return tuple((0, int(x), "") if x.isdigit() else (1, 0, x) for x in parts)


def _check_pin(pin: Pin, r: Rules) -> None:
    if pin.role not in ROLES:
        raise SymbolStyleError(f"pin {pin.designator}: role {pin.role!r} is not one of {', '.join(ROLES)}")
    if not pin.name or not pin.designator:
        raise SymbolStyleError("every pin needs a name and a designator")
    if pin.name.endswith(r.active_low_suffixes) and not pin.pair:
        raise SymbolStyleError(f"pin {pin.designator} {pin.name}: mark it active_low instead of a _N/# suffix")
    if r.nc_name.match(pin.name.upper()) and (pin.electrical or ELECTRICAL[pin.role]) != r.nc_electrical:
        raise SymbolStyleError(f"pin {pin.designator} {pin.name}: a no-connect pin is {r.nc_electrical} "
                               "(symbol.pin_semantics.nc_pins)")


def _check_group(group: Group, r: Rules) -> None:
    if r.unused_separate and group.pins and all(p.role == "unused" for p in group.pins):
        classes = {unused_class(p.name) or "NC" for p in group.pins}
        if len(classes) > 1:
            raise SymbolStyleError(f"group {group.name}: {', '.join(sorted(classes))} pins each form their own group")


def _balanced_sides(part: Part, r: Rules) -> dict[int, str] | None:
    """Single-rail power units (only supplies, or only grounds): rails spread over both edges, in order."""
    roles = {pin.role for group in part.groups for pin in group.pins}
    if part.kind != "power" or roles not in ({"supply"}, {"ground"}): return None
    if not r.balance_single_rail[0 if roles == {"supply"} else 1]: return None
    if any(group.side for group in part.groups) or len(part.groups) < 2: return None
    rows = {"left": 0, "right": 0}
    sides: dict[int, str] = {}
    for group in part.groups:
        side = "left" if rows["left"] <= rows["right"] else "right"
        sides[id(group)] = side
        rows[side] += len(_group_rows(group)) + 1
    return sides


def _group_side(group: Group, part: Part, kind: str, edge: str | None, r: Rules,
                balanced: dict[int, str] | None = None, order: str = "functional") -> str:
    roles = {pin.role for pin in group.pins}
    if kind == "connector" and part.sequential and len(part.groups) == 1 and group.side == edge:
        return edge  # type: ignore[return-value]  # physical order: one block, pins 1..n
    if "supply" in roles and "ground" in roles:
        raise SymbolStyleError(f"group {group.name}: supplies and grounds are distinct rails; use two groups")
    if kind == "connector":
        if order == "opposite-edge" and group.side in ("left", "right"):
            return group.side  # contacts of the other side of the part (switch, shell, mirrored row) may face away
        if group.side and group.side != edge:
            raise SymbolStyleError(f"connector group {group.name}: every pin sits on the declared edge {edge}"
                                   " (an opposite-edge-contacts connector may place a group on the other edge)")
        return edge  # type: ignore[return-value]
    if part.kind == "power":
        if roles - {"supply", "ground"}:
            raise SymbolStyleError(f"power unit {part.name}: only supply and ground pins belong here")
        if balanced is not None:
            return balanced[id(group)]
        expected = "left" if roles == {"supply"} else "right"
        if group.side and group.side != expected:
            raise SymbolStyleError(f"power unit {part.name}: supplies go left, grounds right")
        return expected
    if roles & {"supply", "ground"}:
        if group.side not in (None, "left"):
            raise SymbolStyleError(f"group {group.name}: supplies and grounds sit on the left edge")
        return "left"
    if group.side:
        if group.side not in ("left", "right"):
            raise SymbolStyleError(f"group {group.name}: side must be left or right (no top or bottom pins)")
        return group.side
    outputs = sum(pin.role == "output" for pin in group.pins)
    return "right" if outputs * 2 > len(group.pins) else "left"


def _group_rows(group: Group) -> list[Pin | None]:
    """One group's rows: a differential pair keeps adjacent rows with an empty row around it."""
    rows: list[Pin | None] = []
    pins = list(group.pins)
    seen: set[str] = set()
    for pin in pins:
        if pin.pair:
            if pin.pair in seen: continue
            seen.add(pin.pair)
            members = sorted((p for p in pins if p.pair == pin.pair), key=lambda p: 0 if p.polarity == "p" else 1)
            if len(members) != 2 or {p.polarity for p in members} != {"p", "n"}:
                raise SymbolStyleError(f"pair {pin.pair}: exactly one p and one n pin required")
            if rows and rows[-1] is not None: rows.append(None)
            rows.extend(members); rows.append(None)
        else:
            rows.append(pin)
    while rows and rows[-1] is None: rows.pop()
    return rows


def _join(groups: list[Group]) -> list[Pin | None]:
    rows: list[Pin | None] = []
    for group in groups:
        if rows: rows.append(None)
        rows.extend(_group_rows(group))
    return rows


def _last_ground_key(group: Group, r: Rules) -> int:
    return 1 if any(r.last_ground.match(p.name.upper()) for p in group.pins) else 0


def _column(groups: list[Group], r: Rules) -> tuple[list[Pin | None], list[Pin | None]]:
    """Top block (supplies, signals, unused) and bottom block (grounds; DAP/shield last)."""
    supplies = [g for g in groups if g.pins and all(p.role == "supply" for p in g.pins)]
    grounds = [g for g in groups if g.pins and all(p.role == "ground" for p in g.pins)]
    unused = [g for g in groups if g.pins and all(p.role == "unused" for p in g.pins)]
    signals = [g for g in groups if g.pins and g not in supplies and g not in grounds and g not in unused]
    grounds.sort(key=lambda g: _last_ground_key(g, r))
    return _join(supplies + signals + unused), _join(grounds)


def boxed(name: str, prefix: str, parts: list[Part], *, description: str = "", kind: str = "chip",
          edge: str | None = None, pin_length: int | None = None, profile: DrawingProfile | None = None,
          connector_class: str | None = None) -> dict:
    """Lay out a boxed symbol (chip or connector) from grouped pins.

    A connector's pin order comes from its class (``symbol.connectors``): ``physical`` classes (headers,
    sockets, terminal blocks, wire-to-board, board-to-board) list pins 1..n; ``functional`` classes (USB,
    HDMI, RJ45, card slots, audio jacks) keep supply top, ground bottom and interfaces together."""
    r = rules(profile)
    conn_order = r.connector_order(name, connector_class) if kind == "connector" else "functional"
    if kind != "connector" and connector_class:
        raise SymbolStyleError(f"{name}: only connectors have a connector class")
    if kind not in ("chip", "connector"):
        raise SymbolStyleError("boxed kind must be chip or connector")
    if kind == "connector" and edge not in ("left", "right"):
        raise SymbolStyleError(f"{name}: a connector declares the edge facing the circuit (left or right)")
    if kind == "chip" and edge is not None:
        raise SymbolStyleError(f"{name}: only connectors declare an edge")
    if not parts:
        raise SymbolStyleError(f"{name}: at least one part required")
    every = [pin for part in parts for group in part.groups for pin in group.pins]
    for pin in every: _check_pin(pin, r)
    for part in parts:
        for group in part.groups: _check_group(group, r)
    if len({pin.designator for pin in every}) != len(every):
        raise SymbolStyleError(f"{name}: pin designators must be unique")
    designators = [pin.designator for pin in every]
    length = pin_length or dense_pin_length(prefix, designators, r.profile)
    if length not in (r.boxed_length, r.dense_length) or length not in r.allowed_lengths:
        raise SymbolStyleError(f"{name}: boxed pins are {r.boxed_length} mil ({r.dense_length} mil for dense U parts)")
    if length == r.dense_length != r.boxed_length and not is_dense(prefix, designators, r.profile):
        raise SymbolStyleError(f"{name}: {r.dense_length} mil pins are only for dense U parts")
    out_parts = []
    for number, part in enumerate(parts, 1):
        if conn_order == "physical":
            ordered = sorted((p for g in part.groups for p in g.pins), key=lambda p: designator_key(p.designator))
            part = Part(part.name, [Group("pins", ordered, side=edge)], kind=part.kind,
                        atomic_height_exception=part.atomic_height_exception, sequential=True)
        balanced = _balanced_sides(part, r)
        sides: dict[str, list[Group]] = {"left": [], "right": []}
        for group in part.groups: sides[_group_side(group, part, kind, edge, r, balanced, conn_order)].append(group)
        columns = {side: _column(groups, r) for side, groups in sides.items()}
        sequential = (part.sequential or (part.kind == "power" and balanced is None)
                      or any(p.pair for g in part.groups for p in g.pins))
        placed_rows: dict[str, list[tuple[int, Pin]]] = {"left": [], "right": []}
        if sequential:
            order = ([g for g in part.groups if all(p.role == "supply" for p in g.pins)] +
                     # everything else, incl. a physical-order block mixing supplies and grounds (header 3V3 + GND)
                     [g for g in part.groups if not all(p.role == "supply" for p in g.pins)
                      and not all(p.role == "ground" for p in g.pins)] +
                     sorted([g for g in part.groups if all(p.role == "ground" for p in g.pins)],
                            key=lambda g: _last_ground_key(g, r)))
            cursor = 0
            for group in order:
                side = next(side for side, groups in sides.items() if group in groups)
                rows = _group_rows(group)
                placed_rows[side] += [(cursor + i, p) for i, p in enumerate(rows) if p is not None]
                cursor += len(rows) + 1
            height_rows = cursor - 1
        else:
            height_rows = max(len(top) + (1 if top and bottom else 0) + len(bottom) for top, bottom in columns.values())
            for side, (top, bottom) in columns.items():
                placed_rows[side] = [(i, p) for i, p in enumerate(top) if p is not None] + \
                    [(height_rows - len(bottom) + i, p) for i, p in enumerate(bottom) if p is not None]
        if height_rows <= 0:
            raise SymbolStyleError(f"{name} part {part.name}: no pins")
        names = {side: [(p.name if not p.active_low else overbar(p.name.upper())) for p in top + bottom if p]
                 for side, (top, bottom) in columns.items()}
        width = max(body_width(names["left"], names["right"], r.profile), r.reviewed_minimum(name, number))
        height = (height_rows + 1) * r.grid
        exception = part.atomic_height_exception or r.height_exception(name, number)
        if width > r.max_width:
            raise SymbolStyleError(f"{name} part {part.name}: body would be {width} mil wide (cap {r.max_width}); "
                                   "split by interface or use a reviewed display alias")
        if height > r.max_height:
            raise SymbolStyleError(f"{name} part {part.name}: body would be {height} mil high (sheet envelope {r.max_height}); "
                                   "split by complete interface, I/O bank or power domain")
        if height > r.fit_height and not exception:
            raise SymbolStyleError(f"{name} part {part.name}: body would be {height} mil high (fit {r.fit_height}); "
                                   "split by complete interface or name an atomic-height exception")
        if width + 2 * length > r.max_terminal_width:
            raise SymbolStyleError(f"{name} part {part.name}: terminals span {width + 2 * length} mil "
                                   f"(sheet envelope {r.max_terminal_width})")
        pins = []
        for side, placed in placed_rows.items():
            margin = r.io_number_margin if any((p.electrical or ELECTRICAL[p.role]) == "bidirectional" for _, p in placed) else 0
            for row, pin in placed:
                pins.append(_placed(pin, number, side, 0 if side == "left" else width, -(row + 1) * r.grid, length,
                                    group=next(g.name for g in part.groups if pin in g.pins), labels=True))
                pins[-1]["number_margin"] = margin
        body = [0, -height, width, 0]
        out_parts.append({"part_id": number, "name": part.name, "kind": part.kind, "body": body,
                          "atomic_height_exception": exception if height > r.fit_height else part.atomic_height_exception,
                          "pins": pins,
                          "graphics": [{"type": "rectangle", "bounds": body, "line_color": r.body_line,
                                        "fill_color": r.body_fill, "line_width": r.body_stroke, "solid": True}]})
    first = out_parts[0]["body"]
    family, size = text_font(prefix, designators, r.profile)
    return {"name": name, "prefix": prefix, "description": description, "style": "boxed", "kind": kind,
            "parts": out_parts, "font": [family, size], "profile": r.profile.name,
            "connector_order": conn_order if kind == "connector" else None,
            "designator": {"at": [first[0], first[3] + r.offset], "justification": "bottom-left"},
            "comment": {"at": [first[0], first[1] - r.offset], "justification": "top-left"}}


def _placed(pin: Pin, part: int, side: str, x: int, y: int, length: int, *, group: str, labels: bool,
            orientation: int | None = None) -> dict:
    shown = overbar(pin.name.upper()) if pin.active_low else pin.name.upper()
    return {"designator": str(pin.designator), "name": shown, "original_name": pin.original_name or pin.name,
            "role": pin.role, "electrical": pin.electrical or ELECTRICAL[pin.role], "part_id": part,
            "side": side, "at": [x, y], "length": length,
            "orientation": orientation if orientation is not None else (180 if side == "left" else 0),
            "show_name": labels, "show_number": labels, "group": group,
            "pair": pin.pair, "polarity": pin.polarity, "extra": dict(pin.extra)}


def _line(points: list[tuple[int, int]]) -> dict:
    return {"type": "line", "points": [list(p) for p in points], "color": None, "line_width": None}  # profile colour/stroke, see glyph()


_LEADS = [_line([(-100, 0), (-30, 0)]), _line([(30, 0), (100, 0)])]
_PLATES = [_line([(-30, -100), (-30, 100)]), _line([(30, -100), (30, 100)])]
_DIODE = [_line([(-50, -50), (-50, 50), (50, 0), (-50, -50)]), _line([(50, -50), (50, 50)]),
          _line([(-100, 0), (-50, 0)]), _line([(50, 0), (100, 0)])]
_ARROWS = [_line([(0, 60), (50, 110)]), _line([(30, 110), (50, 110), (50, 90)]),
           _line([(40, 40), (90, 90)]), _line([(70, 90), (90, 90), (90, 70)])]
GLYPHS: dict[str, dict[str, Any]] = {
    "resistor": {"graphics": [_line([(-100, -40), (100, -40), (100, 40), (-100, 40), (-100, -40)])],
                 "pins": ("1", "2"), "extent": (-100, -40, 100, 40)},
    "capacitor": {"graphics": _LEADS + _PLATES, "pins": ("1", "2"), "extent": (-100, -100, 100, 100)},
    "capacitor-polarized": {"graphics": _LEADS + _PLATES + [_line([(-90, 70), (-50, 70)]), _line([(-70, 50), (-70, 90)])],
                            "pins": ("+", "-"), "extent": (-100, -100, 100, 100)},
    "diode": {"graphics": _DIODE, "pins": ("A", "K"), "extent": (-100, -50, 100, 50)},
    "led": {"graphics": _DIODE + _ARROWS, "pins": ("A", "K"), "extent": (-100, -50, 100, 110)},
    "testpoint": {"graphics": [_line([(0, 0), (50, 50), (0, 100), (-50, 50), (0, 0)])], "pins": ("1",),
                  "extent": (-50, 0, 50, 100)},
}


def glyph(glyph_class: str, name: str, prefix: str, *, description: str = "",
          designators: tuple[str, ...] | None = None, profile: DrawingProfile | None = None) -> dict:
    """A direct-glyph symbol (no body box, 100 mil pins, hidden pin text) from the reviewed templates."""
    r = rules(profile)
    template = GLYPHS.get(glyph_class)
    if template is None:
        raise SymbolStyleError(f"unknown glyph {glyph_class!r}; known: {', '.join(sorted(GLYPHS))}")
    if glyph_class not in r.glyph_allowlist:
        raise SymbolStyleError(f"glyph {glyph_class!r} is not on the profile's direct-glyph allowlist; draw it boxed")
    length = r.glyph_length
    names = template["pins"]
    designators = designators or tuple(str(i + 1) for i in range(len(names)))
    if len(designators) != len(names):
        raise SymbolStyleError(f"{name}: glyph {glyph_class} has {len(names)} pin(s)")
    if len(names) == 1:
        pins = [_placed(Pin(designators[0], names[0], "passive"), 1, "bottom", 0, 0, length, group="terminal",
                        labels=False, orientation=270)]
    else:
        pins = [_placed(Pin(designators[0], names[0], "passive"), 1, "left", -100, 0, length, group="terminal", labels=False),
                _placed(Pin(designators[1], names[1], "passive"), 1, "right", 100, 0, length, group="terminal", labels=False)]
    left, bottom, right, top = template["extent"]
    return {"name": name, "prefix": prefix, "description": description, "style": "glyph", "kind": glyph_class,
            "parts": [{"part_id": 1, "name": name, "kind": "signal", "body": [left, bottom, right, top],
                       "pins": pins, "graphics": [dict(item, color=r.glyph, line_width=r.glyph_stroke)
                                                  for item in template["graphics"]]}],
            "font": [r.font_family, r.font_size], "profile": r.profile.name,
            **_glyph_anchors(top, bottom, len(names) > 1, r)}


def _glyph_anchors(top: int, bottom: int, two: bool, r: Rules) -> dict:
    o = r.offset
    return {"designator": {"at": [0, max(top, 0) + o if two else top + o], "justification": "bottom-center"},
            "comment": {"at": [0, min(bottom, -100) - o if two else -100 - o], "justification": "top-center"}}


# ------------------------------------------------------------------ emitters

def _mil(value: int) -> str:
    return f"{value}mil"


def to_bundle_resource(symbol: dict, profile: DrawingProfile | None = None) -> dict:
    """Library bundle (short form) resource for one symbol. A multi-part symbol writes every part's graphics and
    pins with their ``part`` number and the spec's ``part_count``; a single-part symbol keeps the short form's
    defaults (part 1, no part_count)."""
    r = rules(profile)
    multi = len(symbol["parts"]) > 1
    prims: list[dict] = [_text("designator", symbol, symbol["designator"], r, value=symbol["prefix"] + "?"),
                         _text("parameter", symbol, symbol["comment"], r, value="*", name="Comment")]
    for part in symbol["parts"]:
        start = len(prims)
        _part_primitives(part, prims, r)
        if multi:
            for item in prims[start:]:
                item["part"] = part["part_id"]
    spec = {"description": symbol["description"], "implementations": [], "primitives": prims}
    if multi:
        spec["part_count"] = len(symbol["parts"])
    return {"address": "schlib.symbol." + symbol["name"].lower(), "kind": "symbol", "name": symbol["name"], "spec": spec}


def _part_primitives(part: dict, prims: list[dict], r) -> None:
    for item in part["graphics"]:
        if item["type"] == "rectangle":
            b = item["bounds"]
            prims.append({"kind": "rectangle", "at": [_mil(b[0]), _mil(b[1])], "corner": [_mil(b[2]), _mil(b[3])],
                          "color": item["line_color"], "area_color": item["fill_color"], "solid": True,
                          "line_width": item["line_width"]})
        elif len(item["points"]) == 2:
            a, c = item["points"]
            prims.append({"kind": "line", "at": [_mil(a[0]), _mil(a[1])], "corner": [_mil(c[0]), _mil(c[1])],
                          "color": item["color"], "line_width": item["line_width"]})
        else:
            prims.append({"kind": "polyline", "vertices": [[_mil(x), _mil(y)] for x, y in item["points"]],
                          "color": item["color"], "line_width": item["line_width"]})
    names = {"power": "Power", "input": "Input", "output": "Output", "bidirectional": "I/O", "io": "I/O",
             "passive": "Passive", "open-collector": "Open Collector", "high-impedance": "HiZ", "open-emitter": "Open Emitter"}
    for pin in part["pins"]:
        prims.append({"kind": "pin", "designator": pin["designator"], "name": pin["name"],
                      "at": [_mil(pin["at"][0]), _mil(pin["at"][1])], "length": _mil(pin["length"]),
                      "orientation": f"{pin['orientation']} Degrees", "electrical": names[pin["electrical"]],
                      "show_name": pin["show_name"], "show_designator": pin["show_number"], "color": r.pin_color,
                      **({"designator_margin": _mil(pin["number_margin"])} if pin.get("number_margin") else {})})


def _font_spec(symbol: dict, r: Rules, size_key: str) -> dict | None:
    """An explicit font only where the profile wants other than Altium's default text font (large devices)."""
    family, size = symbol.get("font") or (r.font_family, r.font_size)
    if (family, size) == ("Times New Roman", 10): return None
    return {"name": family, size_key: size, "rotation": 0, "underline": False, "italic": False, "bold": False,
            "strikeout": False}


def _text(kind: str, symbol: dict, anchor: dict, r: Rules, *, value: str, name: str | None = None) -> dict:
    item = {"kind": kind, "part": -1, "value": value, "at": [_mil(anchor["at"][0]), _mil(anchor["at"][1])],
            "autoposition": r.auto_position, "justification": JUSTIFY[anchor["justification"]],
            "color": r.designator_color if kind == "designator" else r.parameter_color}
    if name: item["name"] = name
    font = _font_spec(symbol, r, "size")
    if font: item["font_spec"] = font
    return item


def _bgr(color: str) -> int:
    rgb = int(color[1:], 16)
    return ((rgb & 0xFF) << 16) | (rgb & 0xFF00) | (rgb >> 16)


def anchors_internal(symbol: dict, profile: DrawingProfile | None = None) -> list[dict]:
    """Designator and Comment primitives (Altium internal units) for the managed SchLib writer."""
    from .native_units import mil_to_coord
    r = rules(profile)
    out = []
    for kind, anchor, value, name in (("designator", symbol["designator"], symbol["prefix"] + "?", "Designator"),
                                      ("parameter", symbol["comment"], "*", "Comment")):
        just = list(JUSTIFY).index(anchor["justification"])
        item = {"kind": kind, "part": -1, "display_mode": 0, "name": name, "value": value,
                "at_internal": [mil_to_coord(anchor["at"][0]), mil_to_coord(anchor["at"][1])],
                "autoposition": r.auto_position, "hidden": False, "show_name": False,
                "color": _bgr(r.designator_color if kind == "designator" else r.parameter_color),
                "justification": {0: 0, 1: 1, 2: 6, 3: 7}[just]}
        font = _font_spec(symbol, r, "size_internal")
        if font: item["font_spec"] = font
        out.append(item)
    return out


def to_symbol_ir_geometry(symbol: dict) -> dict:
    """Symbol IR ``parts``/``pins``/``graphics`` (mil) for the library-IR documents."""
    ir_parts, ir_pins, ir_graphics = [], [], []
    for part in symbol["parts"]:
        pid = part["part_id"]
        entry = {"id": re.sub(r"[^a-z0-9]+", "-", part["name"].lower()).strip("-"), "part_id": pid,
                 "name": part["name"], "kind": part["kind"], "body_bounds_mil": list(part["body"])}
        if part.get("atomic_height_exception"): entry["atomic_height_exception"] = part["atomic_height_exception"]
        ir_parts.append(entry)
        for pin in part["pins"]:
            extra = dict(pin["extra"])
            if pin["side"] not in ("left", "right"):
                raise SymbolStyleError(f"{symbol['name']}: Symbol IR pins are left or right")
            value = {"id": extra.pop("id", f"pin-{pin['designator']}".lower()), "designator": pin["designator"],
                     "name": pin["name"], "original_name": pin["original_name"], "part_id": pid,
                     "at_mil": list(pin["at"]), "side": pin["side"], "length_mil": pin["length"],
                     "electrical_type": pin["electrical"], "interface": extra.pop("interface", None),
                     "signal_role": extra.pop("signal_role", pin["role"]),
                     "power_domain": extra.pop("power_domain", None), "hidden": False}
            if pin["pair"]: value.update(pair_id=pin["pair"], polarity=pin["polarity"])
            value.update(extra)
            ir_pins.append(value)
        for index, item in enumerate(part["graphics"]):
            gid = f"{'body' if item['type'] == 'rectangle' else 'glyph'}-{pid}-{index}"
            if item["type"] == "rectangle":
                ir_graphics.append({"id": gid, "type": "rectangle", "part_id": pid, "bounds_mil": list(item["bounds"]),
                                    "line_color": item["line_color"], "fill_color": item["fill_color"],
                                    "line_width": item["line_width"], "solid": True})
            else:
                ir_graphics.append({"id": gid, "type": "line", "part_id": pid, "points_mil": [list(p) for p in item["points"]],
                                    "color": item["color"], "line_width": item["line_width"]})
    return {"parts": ir_parts, "pins": ir_pins, "graphics": ir_graphics,
            "symbol_kind": "passive-glyph" if symbol["style"] == "glyph" else symbol["kind"]}


def anchors_for_ir(document: dict, profile: DrawingProfile | None = None) -> dict:
    """Recompute the fixed designator/comment anchors of a Symbol IR document (style-derived, not stored)."""
    r = rules(profile)
    first = sorted(document["parts"], key=lambda item: item["part_id"])[0]["body_bounds_mil"]
    prefix = document["designator_prefix"]
    if document.get("symbol_kind") == "passive-glyph":
        two = len([p for p in document["pins"] if p["part_id"] == 1]) > 1
        return {"name": document["name"], "prefix": prefix, "font": [r.font_family, r.font_size],
                **_glyph_anchors(first[3], first[1], two, r)}
    return {"name": document["name"], "prefix": prefix,
            "font": list(text_font(prefix, [str(p["designator"]) for p in document["pins"]], r.profile)),
            "designator": {"at": [first[0], first[3] + r.offset], "justification": "bottom-left"},
            "comment": {"at": [first[0], first[1] - r.offset], "justification": "top-left"}}
