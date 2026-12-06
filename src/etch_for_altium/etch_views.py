"""Compact design views for ``etch view``: a first read of a design that fits an agent's context.

Every view is derived from one ``etch export`` document (``org.etch.design-export``, see
``etch_design.normalize``); nothing here talks to Altium. Kinds:

- ``netlist``   one line per net: name, pin count, pins (``U500-19``)
- ``parts``     designator, value, part number, fitted, sheet, footprint
- ``placement`` designator, x, y, rotation, side
- ``stackup``   one line per layer
- ``part DES``  card: value, part number, datasheet, sheet, sheet position, board position, every pin (name, net)
- ``net NAME``  card: every pin; for each two-pin part on the net, the net on its other side
- ``near DES``  parts whose centre lies within ``--within`` mm (centre distance)

Filters (``--sheet``, ``--net``, ``--part`` globs, ``--fitted-only``) narrow the list views. Output is
text by default, or ``tsv`` / ``json``. No timing or bookkeeping fields appear in any view.
"""
from __future__ import annotations

import fnmatch
import json
import math
import re
import dataclasses
from dataclasses import dataclass
from typing import Any

from .etch_design import pin_ref, split_pin, upgrade

KINDS = ("netlist", "parts", "placement", "stackup", "part", "net", "near")
TARGET_KINDS = {"part", "net", "near"}
FORMATS = ("text", "tsv", "json")

#: Parameter names (lower case, letters and digits only) that hold the manufacturer part number, in preference order.
_PART_NUMBER_KEYS = ("manufacturerpartnumber", "manufacturerpartnumber1", "mpn", "mfrpartnumber", "mfrpn", "manufacturerpn",
                     "partnumber", "pn")
_DATASHEET_KEYS = ("datasheet", "datasheeturl", "datasheetlink", "componentlink1url", "helpurl")


class ViewError(ValueError):
    """A view request that cannot be answered from the export (unknown designator/net, bad filter)."""


@dataclass(frozen=True)
class Filters:
    sheet: str | None = None
    net: str | None = None
    part: str | None = None
    fitted_only: bool = False


def _key(name: str) -> str:
    return re.sub(r"[^a-z0-9]", "", name.lower())


def _natural(text: str) -> list:
    return [int(part) if part.isdigit() else part.lower() for part in re.split(r"(\d+)", str(text))]


def _glob(pattern: str | None, value: str | None) -> bool:
    return pattern is None or fnmatch.fnmatchcase(str(value or "").lower(), pattern.lower())


def _num(value: Any) -> str:
    if value is None:
        return "-"
    number = float(value)
    return str(int(number)) if number == int(number) else f"{number:.4f}".rstrip("0").rstrip(".")


def value_of(component: dict) -> str:
    """The part's value as an engineer reads it: the Comment, with ``=Param`` resolved from the parameters."""
    comment = str(component.get("comment") or "")
    parameters = component.get("parameters") or {}
    if comment.startswith("="):
        wanted = _key(comment[1:])
        for name, value in parameters.items():
            if _key(name) == wanted:
                return str(value)
    return comment


def part_number(component: dict) -> str:
    parameters = {_key(name): value for name, value in (component.get("parameters") or {}).items()}
    for key in _PART_NUMBER_KEYS:
        if parameters.get(key):
            return str(parameters[key])
    for key, value in parameters.items():
        if "partnumber" in key and "supplier" not in key and value:
            return str(value)
    return ""


def datasheet(component: dict) -> str:
    parameters = {_key(name): value for name, value in (component.get("parameters") or {}).items()}
    for key in _DATASHEET_KEYS:
        if parameters.get(key):
            return str(parameters[key])
    for key, value in sorted(parameters.items()):
        if ("datasheet" in key or (key.startswith("componentlink") and key.endswith("url"))) and value:
            return str(value)
    return ""


class Design:
    """Indexes over one export document."""

    def __init__(self, document: dict):
        if "components" not in document or "nets" not in document:
            raise ViewError("not an etch export document (expected 'components' and 'nets')")
        document = upgrade(document)
        self.document = document
        self.components: dict[str, dict] = document.get("components") or {}
        self.nets: dict[str, list[str]] = {name: [pin_ref(*split_pin(pin)) for pin in pins]
                                           for name, pins in (document.get("nets") or {}).items()}
        self.pin_net: dict[str, str] = {}
        self.part_pins: dict[str, list[str]] = {}
        for name, pins in self.nets.items():
            for pin in pins:
                self.pin_net[pin] = name
                designator = split_pin(pin)[0]
                self.part_pins.setdefault(designator, []).append(pin)
        for pins in self.part_pins.values():
            pins.sort(key=_natural)
        self.has_sheets = any(component.get("sheet") for component in self.components.values())
        board = document.get("board") or {}
        # exports before 1.2.0 carry absolute coordinates and no frame marker
        self.frame: str = board.get("coordinate_frame") or "absolute"
        self.origin_mm: list | None = board.get("origin_mm")

    # ---------------------------------------------------------------- filters
    def pin(self, text: str | None) -> str | None:
        """The pin ``text`` names, in either spelling (``R1-1`` or ``R1.1``), when the design has it."""
        if not text or any(char in text for char in "*?["):
            return None
        ref = pin_ref(*split_pin(text))
        return ref if ref in self.pin_net and text not in self.nets and text not in self.components else None

    def pin_filters(self, filters: Filters) -> Filters:
        """``--net R1-1`` means the net on that pin, ``--part R1-1`` its part (``R1.1`` works too)."""
        net, part = self.pin(filters.net), self.pin(filters.part)
        if net is None and part is None:
            return filters
        return dataclasses.replace(filters, net=self.pin_net[net] if net else filters.net,
                                   part=split_pin(part)[0] if part else filters.part)

    def part_matches(self, designator: str, filters: Filters) -> bool:
        component = self.components.get(designator) or {}
        if filters.fitted_only and not component.get("fitted", True):
            return False
        if filters.part is not None and not _glob(filters.part, designator):
            return False
        if filters.sheet is not None and not _glob(filters.sheet, component.get("sheet")):
            return False
        return True

    def check_filters(self, filters: Filters) -> None:
        if filters.sheet is not None and not self.has_sheets:
            raise ViewError("this export carries no sheet per component; re-export (etch export --no-cache) or drop --sheet")

    def component(self, designator: str) -> dict:
        if designator in self.components:
            return self.components[designator]
        folded = {name.lower(): name for name in self.components}
        if designator.lower() in folded:
            return self.components[folded[designator.lower()]]
        raise ViewError(f"no component {designator!r} in this design")

    def canonical_designator(self, designator: str) -> str:
        if designator in self.components:
            return designator
        folded = {name.lower(): name for name in self.components}
        if designator.lower() in folded:
            return folded[designator.lower()]
        raise ViewError(f"no component {designator!r} in this design")

    def net_name(self, name: str) -> str:
        if name in self.nets:
            return name
        folded = {net.lower(): net for net in self.nets}
        if name.lower() in folded:
            return folded[name.lower()]
        close = sorted(net for net in self.nets if name.lower() in net.lower())[:8]
        hint = f"; similar: {', '.join(close)}" if close else ""
        raise ViewError(f"no net {name!r} in this design{hint}")

    def pins_of(self, designator: str) -> list[str]:
        return self.part_pins.get(designator, [])


# -------------------------------------------------------------------- row views

def netlist_rows(design: Design, filters: Filters) -> list[dict]:
    part_filtered = filters.part is not None or filters.sheet is not None or filters.fitted_only
    rows = []
    for name in sorted(design.nets, key=_natural):
        if not _glob(filters.net, name):
            continue
        pins = design.nets[name]
        if filters.fitted_only:
            pins = [pin for pin in pins if design.components.get(split_pin(pin)[0], {}).get("fitted", True)]
        if part_filtered and not any(design.part_matches(split_pin(pin)[0], filters) for pin in pins):
            continue
        if not pins:
            continue
        rows.append({"net": name, "pin_count": len(pins), "pins": pins})
    return rows


def _filtered_designators(design: Design, filters: Filters) -> list[str]:
    designators = [d for d in sorted(design.components, key=_natural) if design.part_matches(d, filters)]
    if filters.net is not None:
        touching = {split_pin(pin)[0] for name, pins in design.nets.items() if _glob(filters.net, name) for pin in pins}
        designators = [d for d in designators if d in touching]
    return designators


def parts_rows(design: Design, filters: Filters) -> list[dict]:
    rows = []
    for designator in _filtered_designators(design, filters):
        component = design.components[designator]
        row = {"designator": designator, "value": value_of(component), "part_number": part_number(component),
               "fitted": bool(component.get("fitted", True)), "footprint": component.get("footprint") or ""}
        if design.has_sheets:
            row["sheet"] = component.get("sheet") or ""
        rows.append(row)
    return rows


def placement_rows(design: Design, filters: Filters) -> list[dict]:
    rows = []
    for designator in _filtered_designators(design, filters):
        placement = design.components[designator].get("placement")
        if not placement:
            continue
        rows.append({"designator": designator, "x_mm": placement.get("x_mm"), "y_mm": placement.get("y_mm"),
                     "rotation_deg": placement.get("rotation_deg"), "side": placement.get("side")})
    return rows


def stackup_rows(design: Design) -> list[dict]:
    rows = []
    for layer in (design.document.get("board") or {}).get("stackup") or []:
        dielectric = layer.get("dielectric") or {}
        rows.append({"layer": layer.get("name"), "copper_thickness_mm": layer.get("copper_thickness_mm"),
                     "dielectric": dielectric.get("material") or "", "thickness_mm": dielectric.get("thickness_mm"),
                     "dielectric_constant": dielectric.get("dielectric_constant")})
    return rows


# -------------------------------------------------------------------- cards

def part_card(design: Design, designator: str) -> dict:
    designator = design.canonical_designator(designator)
    component = design.components[designator]
    pins = design.pins_of(designator)
    card = {"designator": designator, "value": value_of(component), "part_number": part_number(component),
            "datasheet": datasheet(component), "description": component.get("description") or "",
            "footprint": component.get("footprint") or "", "library_reference": component.get("library_reference") or "",
            "fitted": bool(component.get("fitted", True))}
    if design.has_sheets:
        card["sheet"] = component.get("sheet") or ""
    placement = component.get("placement")
    if location := component.get("sheet_position"):
        card["sheet_position"] = {key: location.get(key) for key in ("sheet", "x_mil", "y_mil", "zone", "zone_reason")}
    if placement:
        card["placement"] = {**{key: placement.get(key) for key in ("x_mm", "y_mm", "rotation_deg", "side")},
                             "frame": design.frame, **({"origin_mm": design.origin_mm} if design.origin_mm else {})}
    card["pin_count"] = component.get("pin_count")
    names = component.get("pin_names") or {}
    card["pins"] = [{"pin": (number := split_pin(pin)[1]), "name": names.get(number, ""), "net": design.pin_net[pin]}
                    for pin in pins]
    return card


def frame_line(frame: str, origin_mm: list | None) -> str:
    """One line naming the coordinate frame of board x/y values."""
    if frame == "board-origin" and origin_mm:
        return f"coordinates: board origin (abs origin {_num(origin_mm[0])}, {_num(origin_mm[1])} mm)"
    return "coordinates: absolute (this export reports no board origin)"


def _two_pin(design: Design, designator: str) -> bool:
    component = design.components.get(designator) or {}
    count = component.get("pin_count")
    return (count == 2) if count else len(design.pins_of(designator)) == 2


def net_card(design: Design, name: str) -> dict:
    name = design.net_name(name)
    pins = []
    for pin in design.nets[name]:
        designator, number = split_pin(pin)
        component = design.components.get(designator) or {}
        row = {"pin": pin, "value": value_of(component)}
        if _two_pin(design, designator):
            others = [other for other in design.pins_of(designator) if other != pin]
            if len(others) == 1:
                row["other_pin"] = others[0]
                row["other_net"] = design.pin_net[others[0]]
            elif not others:
                row["other_net"] = None                       # the other pin is unconnected
        pins.append(row)
    return {"net": name, "pin_count": len(pins), "pins": pins}


def near_rows(design: Design, designator: str, within_mm: float, filters: Filters) -> dict:
    designator = design.canonical_designator(designator)
    origin = design.components[designator].get("placement")
    if not origin:
        raise ViewError(f"{designator} has no board placement in this export")
    rows = []
    for other in _filtered_designators(design, filters):
        placement = design.components[other].get("placement")
        if other == designator or not placement:
            continue
        distance = math.dist((origin["x_mm"], origin["y_mm"]), (placement["x_mm"], placement["y_mm"]))
        if distance <= within_mm:
            rows.append({"designator": other, "centre_distance_mm": round(distance, 3), "side": placement.get("side"),
                         "value": value_of(design.components[other])})
    rows.sort(key=lambda row: (row["centre_distance_mm"], _natural(row["designator"])))
    return {"designator": designator, "x_mm": origin["x_mm"], "y_mm": origin["y_mm"], "side": origin.get("side"),
            "within_mm": within_mm, "parts": rows}


# -------------------------------------------------------------------- formatting

def _cell(value: Any) -> str:
    if value is None or value == "":
        return "-"
    if isinstance(value, bool):
        return "yes" if value else "no"
    if isinstance(value, float):
        return _num(value)
    if isinstance(value, list):
        return " ".join(map(str, value))
    return str(value).replace("\t", " ").replace("\n", " ")


def _table(rows: list[dict], columns: list[str], fmt: str, *, header: bool = True) -> str:
    if fmt == "tsv":
        lines = ["\t".join(columns)] if header else []
        lines += ["\t".join(_cell(row.get(column)) for column in columns) for row in rows]
        return "\n".join(lines)
    # text: columns padded to the widest cell except the last; long tails (pin lists) stay unpadded.
    cells = [[_cell(row.get(column)) for column in columns] for row in rows]
    widths = [max([len(column)] + [len(line[index]) for line in cells]) for index, column in enumerate(columns)]
    def line(values: list[str]) -> str:
        return "  ".join(value.ljust(widths[index]) if index < len(values) - 1 else value
                         for index, value in enumerate(values)).rstrip()
    lines = [line(columns)] if header else []
    return "\n".join(lines + [line(values) for values in cells])


def _netlist_text(rows: list[dict], fmt: str) -> str:
    if fmt == "tsv":
        return _table(rows, ["net", "pin_count", "pins"], "tsv")
    # Net names vary wildly in length; padding them would cost more than it helps.
    return "\n".join(f"{row['net']} ({row['pin_count']}): {' '.join(row['pins'])}" for row in rows)


def _part_card_text(card: dict) -> str:
    lines = [f"{card['designator']}  {card['value'] or '-'}" + ("" if card["fitted"] else "  [not fitted]")]
    for label, key in (("part number", "part_number"), ("description", "description"), ("footprint", "footprint"),
                       ("library ref", "library_reference"), ("datasheet", "datasheet"), ("sheet", "sheet")):
        if card.get(key):
            lines.append(f"{label}: {card[key]}")
    location = card.get("sheet_position")
    if location:
        text = f"sheet position: {location.get('sheet') or '-'} x {_num(location.get('x_mil'))} mil, " \
               f"y {_num(location.get('y_mil'))} mil"
        if location.get("zone"):
            text += f", zone {location['zone']}"
        elif location.get("zone_reason"):
            text += f", no zone ({location['zone_reason']})"
        lines.append(text)
    placement = card.get("placement")
    lines.append("board: " + (f"x {_num(placement['x_mm'])} mm, y {_num(placement['y_mm'])} mm, "
                              f"rot {_num(placement['rotation_deg'])} deg, {placement['side']}" if placement else "not placed"))
    if placement:
        lines.append(frame_line(placement.get("frame") or "absolute", placement.get("origin_mm")))
    total = card.get("pin_count")
    connected = len(card["pins"])
    lines.append(f"pins: {connected} on nets" + (f" of {total}" if total and total != connected else ""))
    lines += [f"  {row['pin']}  {row.get('name') or '-'}  {row['net']}" for row in card["pins"]]
    return "\n".join(lines)


def _net_card_text(card: dict) -> str:
    lines = [f"{card['net']}  ({card['pin_count']} pins)"]
    for row in card["pins"]:
        text = f"  {row['pin']}  {row['value'] or '-'}"
        if "other_net" in row:
            text += f"  -> {row['other_pin']} on {row['other_net']}" if row.get("other_net") else "  -> other pin unconnected"
        lines.append(text)
    return "\n".join(lines)


def _near_text(result: dict, fmt: str) -> str:
    head = (f"{result['designator']} at x {_num(result['x_mm'])} y {_num(result['y_mm'])} mm ({result['side']}): "
            f"{len(result['parts'])} part(s) with centre distance <= {_num(result['within_mm'])} mm")
    table = _table(result["parts"], ["designator", "centre_distance_mm", "side", "value"], fmt)
    return table if fmt == "tsv" else head + ("\n" + table if result["parts"] else "")


def render(document: dict, kind: str, *, target: str | None = None, within: float | None = None,
           filters: Filters | None = None, fmt: str = "text") -> str:
    """The view ``kind`` of an export document as text, TSV or JSON."""
    if kind not in KINDS:
        raise ViewError(f"unknown view {kind!r}; kinds: {', '.join(KINDS)}")
    if fmt not in FORMATS:
        raise ViewError(f"unknown format {fmt!r}; formats: {', '.join(FORMATS)}")
    if kind in TARGET_KINDS and not target:
        raise ViewError(f"view {kind} needs a {'net name' if kind == 'net' else 'designator'}")
    if kind == "near" and within is None:
        raise ViewError("view near needs --within <mm>")
    filters = filters or Filters()
    design = Design(document)
    filters = design.pin_filters(filters)
    design.check_filters(filters)
    if kind == "netlist":
        rows = netlist_rows(design, filters)
        return _dump(rows) if fmt == "json" else _netlist_text(rows, fmt)
    if kind == "parts":
        rows = parts_rows(design, filters)
        columns = ["designator", "value", "part_number", "fitted"] + (["sheet"] if design.has_sheets else []) + ["footprint"]
        return _dump(rows) if fmt == "json" else _table(rows, columns, fmt)
    if kind == "placement":
        rows = placement_rows(design, filters)
        if fmt == "json":
            return _dump(rows)
        table = _table(rows, ["designator", "x_mm", "y_mm", "rotation_deg", "side"], fmt)
        return table if fmt == "tsv" else frame_line(design.frame, design.origin_mm) + "\n" + table
    if kind == "stackup":
        rows = stackup_rows(design)
        return _dump(rows) if fmt == "json" else _table(rows, ["layer", "copper_thickness_mm", "dielectric", "thickness_mm", "dielectric_constant"], fmt)
    if kind == "part":
        card = part_card(design, target)
        if fmt == "json":
            return _dump(card)
        if fmt == "tsv":
            return _table(card["pins"], ["pin", "net", "name"], "tsv")   # name appended last: pin,net stay the first columns
        return _part_card_text(card)
    if kind == "net":
        card = net_card(design, target)
        if fmt == "json":
            return _dump(card)
        if fmt == "tsv":
            return _table(card["pins"], ["pin", "value", "other_pin", "other_net"], "tsv")
        return _net_card_text(card)
    result = near_rows(design, target, float(within), filters)
    return _dump(result) if fmt == "json" else _near_text(result, fmt)


def _dump(value: Any) -> str:
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


def split_operands(operands: list[str]) -> tuple[str | None, str | None]:
    """``etch view <kind>`` operands in either order: the project (.PrjPcb / export .json) and the target."""
    project = target = None
    for operand in operands:
        if operand.lower().endswith((".prjpcb", ".json")) and project is None:
            project = operand
        elif target is None:
            target = operand
        else:
            raise ViewError(f"unexpected operand {operand!r}")
    return project, target
