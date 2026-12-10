"""Declarative read-only questions over the compiled design: nets, pins, parts, classes, pairs, sheets, variants.

Input is one ``etch export`` document (``org.etch.design-export``; live, cached, saved or from a snapshot). Nothing
here talks to Altium and nothing runs user code: a query is a *source* (what rows), *where* filters (all must hold),
an optional *select* (which fields) and a *limit*. Joins are fields: a net's ``pins`` field is its pins with part,
value and electrical type; a part's ``nets`` and ``unconnected_pins`` are its connections.

Also here: :func:`summary` (one-call project overview) and :func:`erc_config` (the project's ERC severities and
connection matrix from a ``project.options.pull`` readback).
"""
from __future__ import annotations

import fnmatch
import re
from collections import Counter
from typing import Any, Iterable

from .etch_design import PIN_TYPES, pin_type, split_pin, upgrade
from .netgraph import Netlist, net_role

SCHEMA = "org.etch.net-query"
SUMMARY_SCHEMA = "org.etch.project-summary"
ERC_SCHEMA = "org.etch.erc-config"
VERSION = "1.0.0"

#: Pin electrical types that drive a net (two or more on one net = a multi-driver net).
DRIVER_TYPES = ("Output", "IO", "OpenCollector", "Power")
SOURCES = ("nets", "pins", "parts", "classes", "diff_pairs", "sheets", "variants")
DEFAULT_LIMIT = 50

#: Named questions: source, where, select, what it answers.
PRESETS: dict[str, tuple[str, tuple[str, ...], tuple[str, ...] | None, str]] = {
    "single-pin-nets": ("nets", ("pin_count<=1",), None, "nets with one pin or none"),
    "unconnected-pins": ("pins", ("net_pin_count<=1",), None, "pins alone on their net (add designator=U1 for one part)"),
    "multi-driver": ("nets", ("drivers>=2",), ("name", "role", "drivers", "driver_pins"),
                     "nets with two or more Output/IO/OpenCollector/Power pins"),
    "rails": ("nets", ("rail=true",), ("name", "role", "pin_count", "power_pins", "sheets"), "power and ground nets"),
    "cross-sheet": ("nets", ("cross_sheet=true",), ("name", "sheets", "pin_count"), "nets with pins on more than one sheet"),
    "diff-pairs": ("diff_pairs", (), None, "differential pairs"),
    "classes": ("classes", (), None, "net and component classes with their members"),
    "hierarchy": ("sheets", (), None, "sheets, their parent/child sheets and counts"),
    "variants": ("variants", (), None, "variants and what each changes"),
}

_DEFAULT_SELECT = {
    "nets": ("name", "role", "pin_count", "drivers", "sheets"),
    "pins": ("pin", "name", "type", "net", "kind", "value"),
    "parts": ("designator", "kind", "value", "mpn", "footprint", "sheet", "fitted"),
    "classes": ("name", "kind", "source", "member_count", "members"),
    "diff_pairs": ("name", "positive_net", "negative_net", "source"),
    "sheets": ("name", "parents", "children", "part_count", "net_count", "cross_sheet_nets"),
    "variants": ("name", "not_fitted", "alternates", "nets_left_open"),
}
_ID = {"nets": "name", "pins": "pin", "parts": "designator", "classes": "name", "diff_pairs": "name", "sheets": "name",
       "variants": "name"}
_OPS = ("!=", "<=", ">=", "=", "<", ">", "~")


class QueryError(ValueError):
    """A query that cannot run (unknown source/field/operator, unknown variant)."""


def _natural(text: str) -> list:
    return [int(part) if part.isdigit() else part.lower() for part in re.split(r"(\d+)", str(text))]


class Design:
    """The export as rows; ``variant`` applies a variant's Not Fitted parts (their pins leave every net)."""

    def __init__(self, document: dict, *, variant: str | None = None):
        document = upgrade(document)
        self.document = document
        self.netlist = Netlist(document)
        self.components = document.get("components") or {}
        project = document.get("project") or {}
        self.variations = project.get("variant_variations") or {}
        self.variant = variant
        if variant is not None:
            names = {name.lower(): name for name in self.variations}
            if variant.lower() not in names:
                known = sorted(set(self.variations) | set(project.get("variants") or []))
                raise QueryError(f"variant {variant!r} has no reported variations (known: {', '.join(known) or 'none'})")
            self.variant = names[variant.lower()]
        changes = self.variations.get(self.variant, {}) if self.variant else {}
        self.removed = {des for des, row in changes.items() if row.get("kind") == "not_fitted"}
        self.alternates = {des: row.get("alternate_part", "") for des, row in changes.items() if row.get("kind") != "not_fitted"}
        self.nets: dict[str, list[str]] = {name: [pin for pin in pins if split_pin(pin)[0] not in self.removed]
                                           for name, pins in self.netlist.nets.items()}
        self.pin_net = {pin: name for name, pins in self.nets.items() for pin in pins}
        classes = document.get("classes") or {}
        self.class_rows = self._classes(classes)
        self.net_classes: dict[str, list[str]] = {}
        self.part_classes: dict[str, list[str]] = {}
        for row in self.class_rows:
            target = self.net_classes if row["kind"] == "net" else self.part_classes if row["kind"] == "component" else None
            for member in row["members"] if target is not None else ():
                target.setdefault(member, []).append(row["name"])
        self.pair_rows = self._pairs(classes, document.get("board") or {})
        self.pair_of = {net: row["name"] for row in self.pair_rows for net in (row["positive_net"], row["negative_net"])}
        self.types_known = any(entry.get("pin_types") for entry in self.components.values())

    # -- helpers -------------------------------------------------------------------------------------------------
    def sheet_of(self, designator: str) -> str:
        entry = self.components.get(designator) or {}
        return str(entry.get("sheet") or (entry.get("sheet_position") or {}).get("sheet") or "")

    def pin_type(self, pin: str) -> str:
        designator, number = split_pin(pin)
        types = (self.components.get(designator) or {}).get("pin_types") or {}
        return pin_type(types[number]) if number in types else ""

    def pin_name(self, pin: str) -> str:
        designator, number = split_pin(pin)
        return str(((self.components.get(designator) or {}).get("pin_names") or {}).get(number, ""))

    @staticmethod
    def _classes(classes: dict) -> list[dict]:
        rows = []
        for key, kind in (("schematic_net_classes", "net"), ("schematic_component_classes", "component")):
            for row in classes.get(key) or []:
                rows.append({"name": row.get("name"), "kind": kind, "source": "schematic", "members": sorted(row.get("members") or [], key=_natural)})
        for row in classes.get("pcb") or []:
            kind = str(row.get("kind") or "").lower()
            kind = "net" if "net" in kind and "pair" not in kind else "component" if "component" in kind else kind or "other"
            rows.append({"name": row.get("name"), "kind": kind, "source": "pcb", "members": sorted(row.get("members") or [], key=_natural)})
        for row in rows:
            row["member_count"] = len(row["members"])
        return rows

    @staticmethod
    def _pairs(classes: dict, board: dict) -> list[dict]:
        rows, seen = [], set()
        for source, items in (("schematic", classes.get("schematic_differential_pairs") or []),
                              ("pcb", board.get("differential_pairs") or [])):
            for item in items:
                positive = item.get("positive_net") or item.get("positive") or ""
                negative = item.get("negative_net") or item.get("negative") or ""
                if not positive or not negative:
                    continue
                name = item.get("name") or re.sub(r"[_]?(?:P|\+)$", "", positive) or positive
                if (positive, negative) in seen:
                    continue
                seen.add((positive, negative))
                rows.append({"name": name, "positive_net": positive, "negative_net": negative, "source": source})
        return sorted(rows, key=lambda row: _natural(row["name"]))

    # -- rows ------------------------------------------------------------------------------------------------------
    def pin_row(self, pin: str) -> dict:
        designator, number = split_pin(pin)
        part = self.netlist.parts.get(designator)
        net = self.pin_net.get(pin, "")
        return {"pin": pin, "designator": designator, "number": number, "name": self.pin_name(pin),
                "type": self.pin_type(pin), "net": net, "net_pin_count": len(self.nets.get(net, [])),
                "kind": part.kind if part else "", "value": part.value_text if part else "",
                "comment": part.comment if part else "", "mpn": self.alternates.get(designator) or (part.part_number if part else ""),
                "sheet": self.sheet_of(designator), "fitted": designator not in self.removed and (part.fitted if part else True)}

    def net_row(self, name: str) -> dict:
        pins = self.nets[name]
        types = {pin: self.pin_type(pin) for pin in pins}
        drivers = [pin for pin, kind in types.items() if kind in DRIVER_TYPES]
        power = [pin for pin, kind in types.items() if kind == "Power"]
        role = net_role(name)
        sheets = sorted({self.sheet_of(split_pin(pin)[0]) for pin in pins} - {""}, key=_natural)
        return {"name": name, "role": role[0] if role else "signal", "role_reason": role[1] if role else "",
                "rail": bool(role) or bool(power), "pin_count": len(pins),
                "part_count": len({split_pin(pin)[0] for pin in pins}), "drivers": len(drivers), "driver_pins": drivers,
                "power_pins": len(power), "sheets": sheets, "cross_sheet": len(sheets) > 1,
                "classes": sorted(self.net_classes.get(name, [])), "diff_pair": self.pair_of.get(name, ""),
                "auto_named": bool(re.match(r"^Net[A-Za-z_]+\d*_\w+$", name)),
                "pins": [self.pin_row(pin) for pin in pins]}

    def part_row(self, designator: str) -> dict:
        part = self.netlist.parts[designator]
        entry = self.components.get(designator) or {}
        pins = [f"{designator}-{number}" for number in part.pins]
        open_pins = [pin for pin in pins if len(self.nets.get(self.netlist.pin_net.get(pin, ""), [])) <= 1]
        declared = entry.get("pin_count")
        variation = (self.variations.get(self.variant, {}) if self.variant else {}).get(designator, {})
        return {"designator": designator, "kind": part.kind, "kind_reason": part.reason, "value": part.value_text,
                "comment": part.comment, "mpn": self.alternates.get(designator) or part.part_number,
                "footprint": part.footprint, "library_reference": part.library_reference,
                "description": part.description, "sheet": self.sheet_of(designator),
                "fitted": designator not in self.removed and part.fitted, "variation": variation.get("kind", ""),
                "alternate_part": self.alternates.get(designator, ""), "classes": sorted(self.part_classes.get(designator, [])),
                "pin_count": declared if isinstance(declared, int) else len(pins), "connected_pins": len(pins) - len(open_pins),
                "unconnected_pins": open_pins,
                "missing_pins": max(0, declared - len(pins)) if isinstance(declared, int) else 0,
                "nets": part.nets, "parameters": dict(part.parameters)}

    def sheet_rows(self) -> list[dict]:
        tree = (self.document.get("project") or {}).get("sheet_hierarchy") or {}
        names = set(tree) | {child for children in tree.values() for child in children}
        names |= {self.sheet_of(des) for des in self.netlist.parts} - {""}
        names |= {doc for doc in (self.document.get("project") or {}).get("documents") or [] if str(doc).lower().endswith(".schdoc")}
        nets = [self.net_row(name) for name in self.nets]
        rows = []
        for name in sorted(names, key=_natural):
            rows.append({"name": name, "parents": sorted(parent for parent, kids in tree.items() if name in kids),
                         "children": list(tree.get(name, [])),
                         "part_count": sum(1 for des in self.netlist.parts if self.sheet_of(des) == name),
                         "net_count": sum(1 for row in nets if name in row["sheets"]),
                         "cross_sheet_nets": sorted((row["name"] for row in nets if row["cross_sheet"] and name in row["sheets"]), key=_natural),
                         "hierarchy_reported": bool(tree)})
        return rows

    def variant_rows(self) -> list[dict]:
        rows = []
        for name in sorted(set(self.variations) | set((self.document.get("project") or {}).get("variants") or []), key=_natural):
            changes = self.variations.get(name)
            if changes is None:
                rows.append({"name": name, "variations_reported": False, "not_fitted": [], "alternates": {}, "nets_left_open": []})
                continue
            removed = {des for des, row in changes.items() if row.get("kind") == "not_fitted"}
            left = [net for net, pins in self.netlist.nets.items()
                    if len(pins) > 1 and len([pin for pin in pins if split_pin(pin)[0] not in removed]) <= 1]
            rows.append({"name": name, "variations_reported": True, "not_fitted": sorted(removed, key=_natural),
                         "alternates": {des: row.get("alternate_part", "") for des, row in sorted(changes.items())
                                        if row.get("kind") != "not_fitted"},
                         "nets_left_open": sorted(left, key=_natural)})
        return rows

    def rows(self, source: str) -> list[dict]:
        if source == "nets":
            return [self.net_row(name) for name in sorted(self.nets, key=_natural)]
        if source == "pins":
            return [self.pin_row(pin) for pin in sorted({pin for pins in self.netlist.nets.values() for pin in pins}, key=_natural)]
        if source == "parts":
            return [self.part_row(des) for des in sorted(self.netlist.parts, key=_natural)]
        if source == "classes":
            return list(self.class_rows)
        if source == "diff_pairs":
            return list(self.pair_rows)
        if source == "sheets":
            return self.sheet_rows()
        if source == "variants":
            return self.variant_rows()
        raise QueryError(f"unknown source {source!r} ({', '.join(SOURCES)})")


# -- where / select -------------------------------------------------------------------------------------------------
def parse_where(text: str) -> tuple[str, str, str]:
    """``pin_count<=1`` / ``type=Output|IO`` / ``mpn~AP2112*`` / ``param.Tolerance=1%`` -> (field, op, value)."""
    match = re.match(r"^\s*([A-Za-z_][\w.\- ]*?)\s*(!=|<=|>=|=|<|>|~)\s*(.*?)\s*$", str(text))
    if not match:
        raise QueryError(f"cannot read the filter {text!r}: use FIELD OP VALUE with OP one of {' '.join(_OPS)}")
    return match.group(1), match.group(2), match.group(3)


def _field(row: dict, name: str) -> Any:
    if name.startswith("param."):
        wanted = re.sub(r"[^a-z0-9]", "", name[6:].lower())
        return next((value for key, value in (row.get("parameters") or {}).items()
                     if re.sub(r"[^a-z0-9]", "", str(key).lower()) == wanted), None)
    if name not in row:
        raise QueryError(f"unknown field {name!r} (fields: {', '.join(sorted(row))}, param.<name> on parts)")
    return row[name]


def _scalar_match(value: Any, op: str, wanted: str) -> bool:
    if op == "~":
        return fnmatch.fnmatchcase(str(value).lower(), wanted.lower())
    if op in ("<", "<=", ">", ">="):
        try:
            left, right = float(value), float(wanted)
        except (TypeError, ValueError):
            return False
        return {"<": left < right, "<=": left <= right, ">": left > right, ">=": left >= right}[op]
    if isinstance(value, bool):
        return value == (wanted.lower() in ("true", "yes", "1"))
    if isinstance(value, (int, float)):
        try:
            return float(value) == float(wanted)
        except ValueError:
            return False
    return str(value if value is not None else "").lower() == wanted.lower()


def _matches(row: dict, field: str, op: str, wanted: str) -> bool:
    value = _field(row, field)
    alternatives = wanted.split("|") if op in ("=", "!=", "~") else [wanted]
    if isinstance(value, (list, tuple)):
        if op in ("<", "<=", ">", ">="):            # list size compares: unconnected_pins>0
            hit = any(_scalar_match(len(value), op, alt) for alt in alternatives)
        else:
            items = [item.get("pin") if isinstance(item, dict) else item for item in value]
            hit = any(_scalar_match(item, "~" if op == "~" else "=", alt) for item in items for alt in alternatives)
    elif isinstance(value, dict):
        hit = any(_scalar_match(key, "~" if op == "~" else "=", alt) for key in value for alt in alternatives)
    else:
        hit = any(_scalar_match(value, "=" if op == "!=" else op, alt) for alt in alternatives)
    return not hit if op == "!=" else hit


def query(document: dict, source: str, *, where: Iterable[str] = (), select: Iterable[str] | None = None,
          limit: int = DEFAULT_LIMIT, variant: str | None = None, sort: str | None = None,
          group_by: str | None = None) -> dict:
    """Rows of ``source`` (or a :data:`PRESETS` name) that pass every ``where``; compact and truncated at ``limit``.
    ``group_by`` aggregates instead: one row per value of that field with ``count`` and ``members`` (row ids)."""
    where = list(where or [])
    preset = PRESETS.get(source)
    if preset:
        source, extra, preset_select, _ = preset
        where = list(extra) + where
        select = select or preset_select
    if source not in SOURCES:
        raise QueryError(f"unknown source {source!r}: one of {', '.join(SOURCES)} or a preset ({', '.join(PRESETS)})")
    design = Design(document, variant=variant)
    filters = [parse_where(text) for text in where]
    rows = [row for row in design.rows(source) if all(_matches(row, *f) for f in filters)]
    if sort:
        reverse = sort.startswith("-")
        key = sort.lstrip("-")
        rows.sort(key=lambda row: (_field(row, key) is None, _natural(_field(row, key)) if isinstance(_field(row, key), str)
                                   else _field(row, key) if not isinstance(_field(row, key), (list, dict)) else len(_field(row, key))),
                  reverse=reverse)
    if group_by:
        groups: dict[str, list[str]] = {}
        for row in rows:
            value = _field(row, group_by)
            groups.setdefault(str(value) if not isinstance(value, (list, dict)) else _text(value), []).append(str(row.get(_ID[source], "")))
        rows = [{group_by: value, "count": len(members), "members": members}
                for value, members in sorted(groups.items(), key=lambda pair: (-len(pair[1]), _natural(pair[0])))]
        select = [group_by, "count", "members"]
    fields = list(select or _DEFAULT_SELECT[source])
    if fields != ["*"]:
        for name in fields:
            if rows and not name.startswith("param."):
                _field(rows[0], name)
    shown = rows[:max(0, int(limit))] if limit else rows
    out_rows = [row if fields == ["*"] else {name: _compact(_field(row, name)) for name in fields} for row in shown]
    result: dict[str, Any] = {"schema": SCHEMA, "version": VERSION, "source": source, "where": where,
                              **({"variant": design.variant} if design.variant else {}),
                              **({"group_by": group_by} if group_by else {}),
                              "count": len(rows), "returned": len(out_rows), "rows": out_rows}
    if len(rows) > len(out_rows):
        result["truncated"] = True
        result["hint"] = (f"{len(rows) - len(out_rows)} more rows: refine with where filters "
                          f"(e.g. {_hint(source)}) or raise limit")
    notes = []
    if source in ("nets", "pins") and not design.types_known and any(
            f[0] in ("drivers", "driver_pins", "power_pins", "type") for f in filters):
        notes.append("the export carries no pin electrical types (an older export or a saved one): driver and type "
                     "filters see none; re-export from Altium")
    if source == "sheets" and design.rows("sheets") and not (design.document.get("project") or {}).get("sheet_hierarchy"):
        notes.append("the export carries no sheet hierarchy: parents/children are empty; re-export from Altium")
    if notes:
        result["notes"] = notes
    return result


def _hint(source: str) -> str:
    return {"nets": "name~USB*", "pins": "designator=U1", "parts": "kind=capacitor", "classes": "kind=net"}.get(source, "name~X*")


def _compact(value: Any) -> Any:
    """A joined pin row shown in a net as ``R1-1 RES 5.1k Passive``-style dicts with only the useful keys."""
    if isinstance(value, list) and value and isinstance(value[0], dict) and "pin" in value[0]:
        return [{key: row[key] for key in ("pin", "name", "type", "kind", "value", "comment", "sheet") if row.get(key) not in ("", None)}
                for row in value]
    return value


def format_text(result: dict) -> list[str]:
    lines = [f"{result['source']}: {result['count']} row(s)" + (f", variant {result['variant']}" if result.get("variant") else "")]
    for row in result["rows"]:
        lines.append("  " + "  ".join(f"{key}={_text(value)}" for key, value in row.items() if value not in ("", None, [], {})))
    if result.get("truncated"):
        lines.append(f"  ... {result['hint']}")
    lines += [f"note: {note}" for note in result.get("notes", [])]
    return lines


def _text(value: Any) -> str:
    if isinstance(value, list):
        return ",".join(_text(item) for item in value) or "-"
    if isinstance(value, dict):
        if "pin" in value:
            return f"{value['pin']}({'/'.join(str(value[k]) for k in ('type', 'kind', 'value') if value.get(k))})"
        return ",".join(f"{key}:{_text(item)}" for key, item in value.items())
    return str(value)


# -- summary ----------------------------------------------------------------------------------------------------------
def summary(document: dict, *, erc: dict | None = None, reasons: int = 3) -> dict:
    """One-call overview: hierarchy, counts, part-kind histogram with reasons, rails, classes, pairs, variants,
    parameter names, compile state; ``erc`` (an :func:`erc_config` result) is folded in when given."""
    design = Design(document)
    project = design.document.get("project") or {}
    kinds: dict[str, Counter] = {}
    for part in design.netlist.parts.values():
        kinds.setdefault(part.kind, Counter())[part.reason] += 1
    histogram = {kind: {"count": sum(counter.values()), "reasons": dict(counter.most_common(reasons))}
                 for kind, counter in sorted(kinds.items(), key=lambda pair: (-sum(pair[1].values()), pair[0]))}
    nets = [design.net_row(name) for name in sorted(design.nets, key=_natural)]
    parameters = Counter(str(key) for entry in design.components.values() for key in (entry.get("parameters") or {}))
    compile_state = dict(project.get("compile") or {})
    compile_state["stale"] = (bool(compile_state.get("needs_compile")) if "needs_compile" in compile_state
                              else None)
    if design.document.get("partial"):
        compile_state["partial_export"] = [row.get("scope") for row in design.document.get("failed_scopes") or []]
    result = {
        "schema": SUMMARY_SCHEMA, "version": VERSION, "project": project.get("name"),
        "export_version": design.document.get("version"), "content_sha256": design.document.get("content_sha256"),
        "sheets": [{key: row[key] for key in ("name", "parents", "children", "part_count", "net_count")}
                   for row in design.sheet_rows()],
        "hierarchy_reported": bool(project.get("sheet_hierarchy")),
        "counts": {"components": len(design.netlist.parts),
                   "fitted": sum(1 for part in design.netlist.parts.values() if part.fitted),
                   "nets": len(nets), "pins": sum(row["pin_count"] for row in nets),
                   "single_pin_nets": sum(1 for row in nets if row["pin_count"] <= 1),
                   "cross_sheet_nets": sum(1 for row in nets if row["cross_sheet"]),
                   "multi_driver_nets": sum(1 for row in nets if row["drivers"] >= 2)},
        "part_kinds": histogram,
        "power_rails": [row["name"] for row in nets if row["rail"]],
        "net_classes": sorted(row["name"] for row in design.class_rows if row["kind"] == "net"),
        "component_classes": sorted(row["name"] for row in design.class_rows if row["kind"] == "component"),
        "diff_pairs": [row["name"] for row in design.pair_rows],
        "variants": sorted(set(project.get("variants") or []) | set(design.variations)),
        "parameter_names": dict(sorted(parameters.items())),
        "project_parameters": sorted(str(key) for key in (project.get("parameters") or {})),
        "pin_types_reported": design.types_known,
        "compile": compile_state,
    }
    if erc is not None:
        result["erc"] = {"severity_counts": erc.get("severity_counts"), "disabled": erc.get("disabled"),
                         "connection_matrix_counts": erc.get("connection_matrix_counts")}
    return result


def format_summary(result: dict) -> list[str]:
    counts = result["counts"]
    lines = [f"project {result['project']}: {counts['components']} parts ({counts['fitted']} fitted), {counts['nets']} nets, "
             f"{counts['pins']} pins; single-pin {counts['single_pin_nets']}, cross-sheet {counts['cross_sheet_nets']}, "
             f"multi-driver {counts['multi_driver_nets']}"]
    for row in result["sheets"]:
        lines.append(f"  sheet {row['name']}: {row['part_count']} parts, {row['net_count']} nets"
                     + (f", children {','.join(row['children'])}" if row["children"] else ""))
    lines.append("  kinds: " + ", ".join(f"{kind} {row['count']}" for kind, row in result["part_kinds"].items()))
    for key in ("power_rails", "net_classes", "component_classes", "diff_pairs", "variants", "project_parameters"):
        lines.append(f"  {key.replace('_', ' ')}: {', '.join(result[key]) or '-'}")
    lines.append(f"  parameters: {', '.join(result['parameter_names']) or '-'}")
    state = result["compile"]
    lines.append(f"  compile: {', '.join(f'{key}={value}' for key, value in state.items())}")
    if result.get("erc"):
        lines.append(f"  erc: {result['erc']['severity_counts']}; matrix {result['erc']['connection_matrix_counts']}")
    return lines


# -- ERC configuration ------------------------------------------------------------------------------------------------
def _find(value: Any, key: str) -> Any:
    if isinstance(value, dict):
        if key in value:
            return value[key]
        for item in value.values():
            found = _find(item, key)
            if found is not None:
                return found
    return None


def _level(text: Any) -> str:
    """``eErrorLevel_Warning`` / ``eErrorLevelNoReport`` -> ``warning`` / ``no_report``."""
    name = re.sub(r"^eErrorLevel_?", "", str(text or ""))
    return re.sub(r"(?<=[a-z])(?=[A-Z])", "_", name).lower() or "unknown"


def _violation(text: Any) -> str:
    """``eError_DuplicateDesignator`` / ``eErrorKind...`` -> ``DuplicateDesignator`` (Altium's enum name, prefix cut)."""
    return re.sub(r"^e(?:ErrorKind|Error|Violation)?_", "", str(text or "")) or str(text)


def _matrix_name(text: Any) -> str:
    return re.sub(r"^e(?:Connection(?:Code)?|Conn)?_?", "", str(text or "")) or str(text)


def erc_config(state: dict) -> dict:
    """Compact ERC configuration from a ``project.options.pull`` readback (read-only, no compile): every violation
    type with its report level, and the pin/port/sheet-entry connection matrix as source -> target -> level."""
    severity = _find(state, "erc_severity")
    matrix = _find(state, "connection_matrix")
    if not isinstance(severity, list) or not isinstance(matrix, list):
        raise QueryError("not a project options readback (expected erc_severity and connection_matrix from project.options.pull)")
    rows = [{"violation": _violation(row.get("kind")), "level": _level(row.get("level"))} for row in severity]
    grid: dict[str, dict[str, str]] = {}
    for row in matrix:
        grid.setdefault(_matrix_name(row.get("source")), {})[_matrix_name(row.get("target"))] = _level(row.get("level"))
    levels = Counter(row["level"] for row in rows)
    return {"schema": ERC_SCHEMA, "version": VERSION, "project_path": _find(state, "project_path"),
            "native_sha256": _find(state, "native_sha256"),
            "authority": "native project options (IProject.DM_ErrorLevels, IProjectProperties.DM_ErrorLevelsForConnections); "
                         "read-only, no compile",
            "violation_count": len(rows), "severity_counts": dict(sorted(levels.items())),
            "disabled": [row["violation"] for row in rows if row["level"] == "no_report"],
            "severity": rows,
            "connection_matrix_counts": dict(sorted(Counter(level for targets in grid.values() for level in targets.values()).items())),
            "reporting_cells": [f"{source}->{target}:{level}" for source, targets in sorted(grid.items())
                                for target, level in sorted(targets.items()) if level != "no_report"],
            "connection_matrix": {"axes": sorted(grid), "levels": grid}}


def format_erc(result: dict, *, all_rows: bool = False) -> list[str]:
    lines = [f"ERC: {result['violation_count']} violation types {result['severity_counts']}; "
             f"connection matrix {len(result['connection_matrix']['axes'])}x{len(result['connection_matrix']['axes'])} "
             f"{result['connection_matrix_counts']}"]
    shown = result["severity"] if all_rows else [row for row in result["severity"] if row["level"] in ("error", "fatal")]
    lines += [f"  {row['violation']}: {row['level']}" for row in shown]
    if not all_rows:
        lines.append("  (errors and fatals only; --all lists every violation type and level)")
    return lines


__all__ = ["DRIVER_TYPES", "PIN_TYPES", "PRESETS", "SOURCES", "Design", "QueryError", "erc_config", "format_erc",
           "format_summary", "format_text", "parse_where", "query", "summary"]
