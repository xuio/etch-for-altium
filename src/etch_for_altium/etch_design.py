"""Structured design export and revision diff for ``etch export`` / ``etch diff``.

``normalize`` turns one ``design.state.inspect`` result (schematic connectivity, BOM, PCB
board/placement/rules) into a compact, stable JSON document an agent or a reviewer can read:
components keyed by designator, nets as sorted pin lists, the board's outline, stackup, rules
and classes, and grouped BOM lines. ``diff`` compares two such documents. ``checkout`` writes a
project folder as it was at a git revision (Git LFS content resolved) so two revisions can be
exported and compared.
"""
from __future__ import annotations

import hashlib
import json
import math
import re
import subprocess
from pathlib import Path
from typing import Any, Callable

from .library_form import COMPONENT_KIND_DEFAULT, FormError, canonical_component_kind

SCHEMA = "org.etch.design-export"
VERSION = "1.6.0"  # 1.1.0: components carry "sheet" (owning SchDoc) when the BOM scope reports it
# 1.2.0: components carry "pin_names" and "sheet_position"; placement and board outline are relative to the board
# origin (board "origin_mm", "coordinate_frame": "board-origin"; "absolute" when the scope reports no origin)
# 1.3.0: components carry "pcb_parameters" (the parameters the PCB component holds itself) and the board carries
# "pcb_parameters_reported": true when the placement scope reported them (design-state 2.4.0)
# 1.4.0: Altium's names: pins "R1-1" (was "R1.1"); sheet_position "x_mil"/"y_mil"; stackup "copper_thickness_mm",
# dielectric "thickness_mm"/"dielectric_constant"; drill pairs "start_layer"/"stop_layer"; rule kinds by Altium name
# ("Clearance", not 0). :func:`upgrade` reads every older export in this form.
# 1.5.0: components carry "component_kind" (the schematic component type: "net_tie", "jumper", ...) and
# "pcb_component_kind" (the placed footprint's) when it is not "standard"; a standard part's entry is unchanged
# 1.6.0: components carry "pin_types" (pin -> Altium pin electrical type: "Input", "IO", "Output", "OpenCollector",
# "Passive", "HiZ", "OpenEmitter", "Power") when the compiled connectivity reports it; "classes" carries
# "schematic_differential_pairs" and "project" carries "variant_variations" (variant -> designator -> kind/alternate)
# when the readback reports them; "project" carries "sheet_hierarchy" (SchDoc -> child SchDocs) and "compile"
# (compiled, needs_compile, violation_count of the project scope). Older exports
# simply lack these keys.
DIFF_SCHEMA = "org.etch.design-diff"
#: 1.3.0: component parameter changes are per parameter ({"added", "removed", "changed"}), rotations compare mod 360
#: 1.4.0: PCB-side component parameter changes as "pcb_parameters" (same groups), when both exports report them
#: 1.5.0: pins as Altium writes them ("R1-1"); older exports are upgraded before they are compared
DIFF_VERSION = "1.5.0"
ROTATION_TOLERANCE_DEG = 0.001
#: BOM parameters that are fields of the component itself, not user parameters.
_STANDARD_PARAMETERS = {"Comment", "Description", "Footprint", "Library Name", "Library Reference", "Component Kind",
                        "Ibis Model", "PCB3D", "Pin Info", "Signal Integrity", "Simulation"}
_NM_PER_MM = 1_000_000
#: Altium's ``TRuleKind`` numbers seen on real boards -> the rule kind name without ``eRule_``. Others stay numbers.
RULE_KIND_NAMES = {
    0: "Clearance", 2: "MaxMinWidth", 6: "PowerPlaneConnectStyle", 7: "RoutingTopology", 8: "RoutingPriority",
    9: "RoutingLayers", 10: "RoutingCornerStyle", 11: "RoutingViaStyle", 12: "PowerPlaneClearance",
    13: "SolderMaskExpansion", 14: "PasteMaskExpansion", 15: "ShortCircuit", 16: "BrokenNets",
    20: "PolygonConnectStyle", 24: "ComponentClearance", 42: "MaxMinHoleSize", 43: "TestPointStyle",
    44: "TestPointUsage", 48: "LayerPair", 49: "FanoutControl", 50: "MaxMinHeight", 51: "DifferentialPairsRouting",
    52: "HoleToHoleClearance", 53: "MinimumSolderMaskSliver", 54: "SilkToSolderMaskClearance",
    55: "SilkToSilkClearance", 56: "NetAntennae", 57: "AssyTestPointStyle", 58: "AssyTestPointUsage",
    59: "SilkToBoardRegion", 62: "ModifiedPolygon"}


def pin_ref(designator: Any, pin: Any) -> str:
    """A pin as Altium writes it in netlists and DRC messages: ``R1-1``."""
    return f"{designator}-{pin}"


def split_pin(ref: Any) -> tuple[str, str]:
    """(designator, pin) of ``R1-1``; etch's older ``R1.1`` is read too."""
    text = str(ref)
    for separator in ("-", "."):
        at = len(text)
        while (at := text.rfind(separator, 0, at)) > 0:
            if at < len(text) - 1:              # a pin named "-" (R1--) splits at the earlier separator
                return text[:at], text[at + 1:]
    return text, ""


def rule_kind_name(kind: Any) -> Any:
    if isinstance(kind, str):
        return kind.removeprefix("eRule_")
    return RULE_KIND_NAMES.get(kind, kind) if isinstance(kind, int) and not isinstance(kind, bool) else kind


def _content_sha256(document: dict) -> str:
    body = {key: value for key, value in document.items() if key not in ("content_sha256", "partial", "failed_scopes")}
    return hashlib.sha256(json.dumps(body, sort_keys=True).encode()).hexdigest()


def _version(document: dict) -> tuple[int, ...]:
    try:
        return tuple(int(part) for part in str(document.get("version") or "0").split("."))
    except ValueError:
        return (0,)


def upgrade(document: dict) -> dict:
    """An export of any earlier version (a cached or saved one) in the current form; current ones pass unchanged."""
    if not isinstance(document, dict) or document.get("schema") != SCHEMA or _version(document) >= (1, 4, 0):
        return document
    result = json.loads(json.dumps(document))
    result["nets"] = {name: [pin_ref(*str(pin).rsplit(".", 1)) if "." in str(pin) else pin for pin in pins]
                      for name, pins in (result.get("nets") or {}).items()}
    for entry in (result.get("components") or {}).values():
        position = entry.get("sheet_position") if isinstance(entry, dict) else None
        if isinstance(position, dict):
            entry["sheet_position"] = {{"x_mils": "x_mil", "y_mils": "y_mil"}.get(key, key): value for key, value in position.items()}
    board = result.get("board") or {}
    board["stackup"] = [_stackup_layer(layer) for layer in board.get("stackup") or []]
    for rule in board.get("rules") or []:
        rule["kind"] = rule_kind_name(rule.get("kind"))
    board["drill_pairs"] = [{{"start": "start_layer", "stop": "stop_layer"}.get(key, key): value for key, value in row.items()}
                            for row in board.get("drill_pairs") or []]
    if "rules" in board:
        board["rules"] = sorted(board["rules"], key=lambda rule: (str(rule.get("kind")), str(rule.get("name"))))
    result["version"] = VERSION
    if "content_sha256" in result:
        result["content_sha256"] = _content_sha256(result)
    return result


def _stackup_layer(layer: dict) -> dict:
    if "copper_mm" not in layer and not isinstance((layer.get("dielectric") or {}).get("height_mm"), (int, float)):
        return layer
    row = {{"copper_mm": "copper_thickness_mm"}.get(key, key): value for key, value in layer.items()}
    if isinstance(row.get("dielectric"), dict):
        row["dielectric"] = {{"height_mm": "thickness_mm", "er": "dielectric_constant"}.get(key, key): value
                             for key, value in row["dielectric"].items()}
    return row


def _scope(values: dict, prefix: str) -> dict:
    """The first scope value whose key starts with ``prefix`` (PCB scopes are keyed per PcbDoc)."""
    for key, value in values.items():
        if key == prefix or key.startswith(prefix + ":"):
            return value if isinstance(value, dict) else {}
    return {}


def _mm(value: Any) -> float | None:
    return None if value is None else round(float(value), 4)


def _set_kind(entry: dict, key: str, value: Any) -> None:
    """Record a component type (any spelling Altium or etch uses) when it is known and not ``standard``."""
    if not value:
        return
    try:
        token = canonical_component_kind(str(value), key)
    except FormError:
        return
    if token != COMPONENT_KIND_DEFAULT:
        entry[key] = token


def normalize(state: dict) -> dict:
    """Compact design document from a ``design.state.inspect`` result (or its ``state``)."""
    state = state.get("state", state)
    values = state.get("scope_values") or {}
    project = _scope(values, "project")
    schematic = _scope(values, "schematic-connectivity").get("connectivity") or {}
    bom = _scope(values, "bom-variants")
    placement = _scope(values, "pcb-geometry-placement")
    stackup = _scope(values, "stackup-drill-impedance")
    rules_scope = _scope(values, "rules-classes-xsignals")
    board = placement.get("board") or stackup.get("board") or {}
    advanced = placement.get("advanced") or rules_scope.get("advanced") or {}
    origin_nm = advanced.get("board_origin_nm") or (placement.get("routing") or {}).get("board_origin_nm")
    origin_mm = [round(float(value) / _NM_PER_MM, 6) for value in origin_nm] if origin_nm else None
    ox, oy = (float(value) / _NM_PER_MM for value in origin_nm) if origin_nm else (0.0, 0.0)   # unrounded

    def rel(value: Any, axis_origin: float) -> float | None:   # an absolute mm value in the board-origin frame
        return None if value is None else round(float(value) - axis_origin, 4)

    components: dict[str, dict] = {}
    for part in bom.get("parts") or []:
        parameters = part.get("parameters") or {}
        components[part["designator"]] = {
            "comment": parameters.get("Comment", ""),
            "description": part.get("description") or parameters.get("Description", ""),
            "library_reference": part.get("libraryReference") or parameters.get("Library Reference", ""),
            "footprint": part.get("footprint") or parameters.get("Footprint", ""),
            "source_library": part.get("sourceLibrary") or parameters.get("Library Name", ""),
            "fitted": bool(part.get("fitted", True)),
            "parameters": {key: value for key, value in sorted(parameters.items())
                           if key not in _STANDARD_PARAMETERS and value not in ("", None)},
        }
        if sheet := _basename(part.get("sourcePath") or part.get("source_path")):
            components[part["designator"]]["sheet"] = sheet          # the SchDoc that owns the part
        _set_kind(components[part["designator"]], "component_kind", parameters.get("Component Kind"))
    for part in schematic.get("parts") or []:
        entry = components.setdefault(part["designator"], {"comment": "", "description": "", "fitted": True, "parameters": {}})
        entry.setdefault("library_reference", part.get("library_reference", ""))
        entry.setdefault("footprint", part.get("footprint", ""))
        entry.setdefault("source_library", part.get("source_library", ""))
        entry["pin_count"] = part.get("pin_count")
        _set_kind(entry, "component_kind", part.get("component_kind"))
        if location := part.get("sheet_location"):
            entry["sheet_position"] = {
                "sheet": _basename(location.get("sheet")),
                **{key[:-1]: None if location.get(key) is None else round(float(location[key]), 1) for key in ("x_mils", "y_mils")},
                "zone": location.get("zone"), "zone_reason": location.get("zone_reason")}
    heights = {row["designator"]: row for row in advanced.get("components") or [] if row.get("designator")}
    for row in (placement.get("rooms") or {}).get("components") or []:
        entry = components.setdefault(row["designator"], {"comment": "", "description": "", "fitted": True, "parameters": {}})
        entry["placement"] = {"x_mm": rel(row["x_nm"] / _NM_PER_MM, ox), "y_mm": rel(row["y_nm"] / _NM_PER_MM, oy),
                              "rotation_deg": row.get("rotation_deg"), "side": "bottom" if row.get("bottom_side") else "top",
                              "locked": bool(row.get("locked"))}
        _set_kind(entry, "pcb_component_kind", row.get("component_kind"))
        if row["designator"] in heights:
            entry["placement"]["height_mm"] = _mm(heights[row["designator"]].get("height_mm"))
    pcb_parameters = placement.get("component_parameters")
    for row in (pcb_parameters or {}).get("components") or []:
        if row.get("designator"):
            entry = components.setdefault(row["designator"], {"comment": "", "description": "", "fitted": True, "parameters": {}})
            entry["pcb_parameters"] = {key: value for key, value in sorted((row.get("parameters") or {}).items())
                                       if value not in ("", None)}

    nets = {}
    for net in schematic.get("nets") or []:
        pins = sorted({pin_ref(pin["designator"], pin["pin"]) for pin in net.get("pins") or []}, key=_natural)
        nets[net.get("name") or net.get("full_name")] = pins
        for pin in net.get("pins") or []:
            if pin.get("pin_name") and pin.get("designator") in components:
                components[pin["designator"]].setdefault("pin_names", {})[str(pin["pin"])] = str(pin["pin_name"])
            if pin.get("electrical") and pin.get("designator") in components:
                components[pin["designator"]].setdefault("pin_types", {})[str(pin["pin"])] = pin_type(pin["electrical"])
    for entry in components.values():
        for key in ("pin_names", "pin_types"):
            if key in entry:
                entry[key] = dict(sorted(entry[key].items(), key=lambda pair: _natural(pair[0])))

    outline = board.get("board_outline") or {}
    segments = [{"line": [[rel(t.get("x1_mm"), ox), rel(t.get("y1_mm"), oy)], [rel(t.get("x2_mm"), ox), rel(t.get("y2_mm"), oy)]]}
                for t in outline.get("tracks") or []]
    segments += [{"arc": {"center": [rel(a.get("center_x_mm"), ox), rel(a.get("center_y_mm"), oy)], "radius": _mm(a.get("radius_mm")),
                          "start_deg": _mm(a.get("start_angle_deg")), "end_deg": _mm(a.get("end_angle_deg"))}}
                 for a in outline.get("arcs") or []]
    layers = [{"name": layer.get("name"), "copper_thickness_mm": _mm(layer.get("copper_thickness_mm")),
               **({"dielectric": {"material": d.get("material"), "thickness_mm": _mm(d.get("height_mm")),
                                  "dielectric_constant": d.get("dielectric_constant"), "loss_tangent": d.get("loss_tangent")}}
                  if (d := layer.get("dielectric")) else {})}
              for layer in board.get("layers") or []]
    rules = sorted(({"name": rule.get("name"), "kind": rule_kind_name(rule.get("rule_kind")), "scope1": rule.get("scope1"),
                     "scope2": rule.get("scope2"), "enabled": rule.get("enabled"), "priority": rule.get("priority")}
                    for rule in board.get("rules") or []), key=lambda rule: (str(rule["kind"]), str(rule["name"])))
    pcb_classes = (rules_scope.get("connectivity") or placement.get("connectivity") or {}).get("classes") or []
    document = {
        "schema": SCHEMA, "version": VERSION,
        "project": {"name": _basename(state.get("project_path")),
                    "parameters": {row.get("name"): row.get("value") for row in (project.get("project_parameters") or {}).get("variables") or []},
                    "variants": sorted(row.get("name") or row.get("description") or "" for row in (project.get("variants") or {}).get("variants") or []),
                    "documents": sorted(_basename(row.get("path") if isinstance(row, dict) else row) for row in project.get("documents") or []),
                    **({"variant_variations": variations} if (variations := _variant_variations(project)) else {}),
                    **({"sheet_hierarchy": tree} if (tree := _sheet_hierarchy(project)) else {}),
                    **({"compile": {key: project[key] for key in ("compiled", "needs_compile", "violation_count") if key in project}}
                       if any(key in project for key in ("compiled", "needs_compile", "violation_count")) else {})},
        "components": dict(sorted(components.items(), key=lambda pair: _natural(pair[0]))),
        "nets": dict(sorted(nets.items())),
        "classes": {"schematic_net_classes": schematic.get("net_classes") or [],
                    "schematic_component_classes": schematic.get("component_classes") or [],
                    **({"schematic_differential_pairs": schematic["differential_pairs"]} if schematic.get("differential_pairs") else {}),
                    "pcb": [{"name": row.get("name"), "kind": row.get("member_kind"), "members": sorted(row.get("members") or [])}
                            for row in pcb_classes]},
        "board": {"file": _basename(board.get("board_file_name")), "dimensions_mm": [_mm((board.get("board_dimensions") or {}).get("width_mm")),
                                                                          _mm((board.get("board_dimensions") or {}).get("height_mm"))],
                  "coordinate_frame": "board-origin" if origin_mm else "absolute",
                  **({"pcb_parameters_reported": True} if isinstance(pcb_parameters, dict) else {}),
                  **({"origin_mm": origin_mm} if origin_mm else {}),
                  "outline": segments, "stackup": layers, "rules": rules,
                  "impedance_profiles": board.get("impedance_profiles") or [],
                  "differential_pairs": advanced.get("differential_pairs") or [],
                  "xsignal_classes": advanced.get("xsignal_classes") or [],
                  "drill_pairs": [{"start_layer": row.get("startLayer"), "stop_layer": row.get("stopLayer"), "kind": row.get("kind"),
                                   "backdrill": bool(row.get("isBackdrill"))} for row in (stackup.get("drill_pairs") or {}).get("pairs") or []]},
        "bom": _bom_lines(components),
    }
    document["content_sha256"] = _content_sha256(document)
    return document


#: Altium's pin electrical types (``TPinElectrical``) by their compact export name.
PIN_TYPES = ("Input", "IO", "Output", "OpenCollector", "Passive", "HiZ", "OpenEmitter", "Power")


def pin_type(value: Any) -> str:
    """``eElectricOpenCollector`` / ``Open Collector`` / ``opencollector`` -> ``OpenCollector``; unknown text unchanged."""
    text = str(value).strip()
    key = re.sub(r"[^a-z]", "", text.lower().removeprefix("eelectric").removeprefix("epin"))
    return next((name for name in PIN_TYPES if name.lower() == key), text)


def _variant_variations(project: dict) -> dict:
    """variant name -> designator -> {"kind": "not_fitted"|"alternate"|..., "alternate_part"} (variants that report them)."""
    result = {}
    for row in (project.get("variants") or {}).get("variants") or []:
        rows = row.get("variations")
        if not isinstance(rows, list):
            continue
        name = row.get("name") or row.get("description") or ""
        result[name] = {str(v.get("designator")): {"kind": _variation_kind(v.get("kind")),
                                                    **({"alternate_part": v["alternate_part"]} if v.get("alternate_part") else {})}
                        for v in rows if v.get("designator")}
    return dict(sorted(result.items()))


def _sheet_hierarchy(project: dict) -> dict:
    """SchDoc name -> the SchDoc names its sheet symbols reference, for project readbacks that report ``child_documents``."""
    rows = [row for row in project.get("documents") or [] if isinstance(row, dict) and "child_documents" in row]
    return {_basename(row.get("path")): sorted(row.get("child_documents") or []) for row in
            sorted(rows, key=lambda row: str(_basename(row.get("path")))) if str(row.get("path") or "").lower().endswith(".schdoc")}


def _variation_kind(value: Any) -> str:
    """``eVariation_NotFitted`` -> ``not_fitted``, ``eVariation_Alternate`` -> ``alternate``."""
    text = str(value or "").removeprefix("eVariation_")
    return re.sub(r"(?<=[a-z])(?=[A-Z])", "_", text).lower() or "unknown"


def _bom_lines(components: dict[str, dict]) -> list[dict]:
    lines: dict[tuple, list[str]] = {}
    for designator, component in components.items():
        if not component.get("fitted", True) or "comment" not in component:
            continue
        key = (component.get("comment", ""), component.get("footprint", ""), component.get("library_reference", ""))
        lines.setdefault(key, []).append(designator)
    return [{"comment": comment, "footprint": footprint, "library_reference": reference,
             "quantity": len(designators), "designators": sorted(designators, key=_natural)}
            for (comment, footprint, reference), designators in sorted(lines.items())]


def _basename(path: Any) -> str | None:
    """Host paths differ per checkout slot; the design document only records file names."""
    return None if not path else str(path).replace("\\", "/").rsplit("/", 1)[-1]


def _natural(text: str) -> list:
    """Sort key: R2 before R10, U2.8 before U2.10."""
    return [int(part) if part.isdigit() else part for part in re.split(r"(\d+)", str(text))]


# --------------------------------------------------------------------------- diff

class DesignDiffError(ValueError):
    """Two exports whose placement frames cannot be compared exactly."""


def _absolute_frame(document: dict, label: str) -> tuple[Callable[[dict], tuple[float, float]], list[float] | None]:
    """(placement -> absolute (x, y) mm, origin_mm) for one export: pre-1.2.0 exports are absolute; 1.2.0 says so in
    board.coordinate_frame ("board-origin" needs board.origin_mm for an exact conversion)."""
    board = document.get("board") or {}
    frame = board.get("coordinate_frame") or "absolute"
    origin = board.get("origin_mm")
    if frame == "absolute":
        return (lambda placement: (placement["x_mm"], placement["y_mm"])), origin
    if frame == "board-origin" and isinstance(origin, list) and len(origin) == 2:
        ox, oy = float(origin[0]), float(origin[1])
        return (lambda placement: (placement["x_mm"] + ox, placement["y_mm"] + oy)), [ox, oy]
    raise DesignDiffError(f"the {label} export (version {document.get('version')}) has coordinate_frame {frame!r} without board.origin_mm; "
                          "its placements cannot be converted exactly to the other export's frame (re-export it with etch export)")


def diff(before: dict, after: dict, *, move_tolerance_mm: float = 0.001) -> dict:
    """What changed between two ``normalize`` documents."""
    before, after = upgrade(before), upgrade(after)
    changes: dict[str, Any] = {"schema": DIFF_SCHEMA, "version": DIFF_VERSION,
                               "before": before.get("content_sha256"), "after": after.get("content_sha256")}
    old, new = before.get("components") or {}, after.get("components") or {}
    # Positions compare in absolute board coordinates (board-origin positions + origin_mm), so a moved origin is one
    # board_origin_changed entry instead of every part moving, and 1.1.0 (absolute) vs 1.2.0 (board-origin) compares exactly.
    to_abs_before, origin_before = _absolute_frame(before, "before")
    to_abs_after, origin_after = _absolute_frame(after, "after")
    changes["position_frame"] = "absolute"
    if origin_before is not None and origin_after is not None and origin_before != origin_after:
        changes["board_origin_changed"] = {"before": origin_before, "after": origin_after}
    changes["components_added"] = sorted(set(new) - set(old), key=_natural)
    changes["components_removed"] = sorted(set(old) - set(new), key=_natural)
    # Only when both sides read them: an older export (no PCB parameters) must not show every part losing them.
    compare_pcb = all((document.get("board") or {}).get("pcb_parameters_reported") for document in (before, after))
    changes["pcb_parameters_compared"] = compare_pcb
    changed, moved = [], []
    for designator in sorted(set(old) & set(new), key=_natural):
        a, b = old[designator], new[designator]
        fields: dict[str, Any] = {key: {"before": a.get(key), "after": b.get(key)}
                                  for key in ("comment", "description", "library_reference", "footprint", "source_library", "fitted",
                                              "component_kind", "pcb_component_kind")
                                  if a.get(key) != b.get(key)}
        if parameters := parameter_changes(a.get("parameters"), b.get("parameters")):
            fields["parameters"] = parameters
        if compare_pcb and (pcb := parameter_changes(a.get("pcb_parameters"), b.get("pcb_parameters"))):
            fields["pcb_parameters"] = pcb
        if fields:
            changed.append({"designator": designator, "changes": fields})
        pa, pb = a.get("placement"), b.get("placement")
        if pa and pb:
            distance = math.dist(to_abs_before(pa), to_abs_after(pb))
            # Altium rewrites 360 as 0 on save: a same-angle, same-place part is not a move.
            if (distance > move_tolerance_mm or not same_rotation(pa.get("rotation_deg"), pb.get("rotation_deg"))
                    or pa.get("side") != pb.get("side")):
                moved.append({"designator": designator, "before": pa, "after": pb, "distance_mm": round(distance, 4)})
    changes["components_changed"] = changed
    changes["components_moved"] = moved
    old_nets, new_nets = before.get("nets") or {}, after.get("nets") or {}
    changes["nets_added"] = {name: new_nets[name] for name in sorted(set(new_nets) - set(old_nets))}
    changes["nets_removed"] = {name: old_nets[name] for name in sorted(set(old_nets) - set(new_nets))}
    changes["nets_changed"] = [{"net": name, "pins_added": sorted(set(new_nets[name]) - set(old_nets[name]), key=_natural),
                                "pins_removed": sorted(set(old_nets[name]) - set(new_nets[name]), key=_natural)}
                               for name in sorted(set(old_nets) & set(new_nets)) if set(old_nets[name]) != set(new_nets[name])]
    board_old, board_new = before.get("board") or {}, after.get("board") or {}
    changes["board_changed"] = sorted(key for key in set(board_old) | set(board_new)
                                      if key != "pcb_parameters_reported" and board_old.get(key) != board_new.get(key))
    old_lines = {(line["comment"], line["footprint"]): line for line in before.get("bom") or []}
    new_lines = {(line["comment"], line["footprint"]): line for line in after.get("bom") or []}
    changes["bom_changed"] = [{"comment": key[0], "footprint": key[1],
                               "before": (old_lines.get(key) or {}).get("quantity", 0), "after": (new_lines.get(key) or {}).get("quantity", 0)}
                              for key in sorted(set(old_lines) | set(new_lines))
                              if (old_lines.get(key) or {}).get("designators") != (new_lines.get(key) or {}).get("designators")]
    changes["classes_changed"] = (before.get("classes") or {}) != (after.get("classes") or {})
    changes["project_parameters_changed"] = ((before.get("project") or {}).get("parameters")
                                              != (after.get("project") or {}).get("parameters"))
    same_export = before.get("content_sha256") == after.get("content_sha256")
    sections = ("board_origin_changed", "components_added", "components_removed", "components_changed", "components_moved",
                "nets_added", "nets_removed", "nets_changed", "board_changed", "bom_changed", "classes_changed",
                "project_parameters_changed")
    changes["identical"] = same_export or not any(changes.get(key) for key in sections)
    if changes["identical"] and not same_export:
        # e.g. a sheet zone, which Altium reports only while the sheet is open: not a design change.
        changes["note"] = "the exports differ only in fields etch diff does not compare"
    return changes


def same_rotation(before: Any, after: Any, tolerance_deg: float = ROTATION_TOLERANCE_DEG) -> bool:
    """Whether two rotations are the same angle (mod 360, within ``tolerance_deg``); a missing one equals only a missing one."""
    if before is None or after is None:
        return before is None and after is None
    delta = (float(before) - float(after)) % 360.0
    return min(delta, 360.0 - delta) <= tolerance_deg


def parameter_changes(before: dict | None, after: dict | None) -> dict:
    """Per-parameter difference of two component parameter maps: ``{"added": {name: value}, "removed": {name: value},
    "changed": {name: {"before", "after"}}}`` with only the non-empty groups; ``{}`` when they are equal."""
    old, new = before or {}, after or {}
    groups = {"added": {name: new[name] for name in sorted(set(new) - set(old))},
              "removed": {name: old[name] for name in sorted(set(old) - set(new))},
              "changed": {name: {"before": old[name], "after": new[name]}
                          for name in sorted(set(old) & set(new)) if old[name] != new[name]}}
    return {group: rows for group, rows in groups.items() if rows}


def _format_parameters(changes: dict, label: str = "parameters") -> str:
    rows = [f"+{name}={json.dumps(value)}" for name, value in changes.get("added", {}).items()]
    rows += [f"-{name}" for name in changes.get("removed", {})]
    rows += [f"{name} {json.dumps(row['before'])} -> {json.dumps(row['after'])}" for name, row in changes.get("changed", {}).items()]
    return label + " " + ", ".join(rows)


def format_diff(changes: dict, *, limit: int = 40) -> list[str]:
    if changes["identical"]:
        return ["no design changes"]
    lines = []

    def section(title: str, rows: list[str]) -> None:
        if rows:
            lines.append(f"{title} ({len(rows)})")
            lines.extend(f"  {row}" for row in rows[:limit])
            if len(rows) > limit:
                lines.append(f"  ... {len(rows) - limit} more (--json for all)")

    section("components added", changes["components_added"])
    section("components removed", changes["components_removed"])
    section("components changed", [f"{row['designator']}: " + "; ".join(
        _format_parameters(value, "pcb parameters" if key == "pcb_parameters" else key)
        if key in ("parameters", "pcb_parameters") and "before" not in value
        else f"{key} {json.dumps(value['before'])} -> {json.dumps(value['after'])}" for key, value in row["changes"].items())
        for row in changes["components_changed"]])
    section("components moved", [f"{row['designator']}: {row['distance_mm']} mm"
                                 + (f", rotation {row['before'].get('rotation_deg')} -> {row['after'].get('rotation_deg')}"
                                    if not same_rotation(row["before"].get("rotation_deg"), row["after"].get("rotation_deg")) else "")
                                 + (f", side {row['after'].get('side')}" if row["before"].get("side") != row["after"].get("side") else "")
                                 for row in changes["components_moved"]])
    section("nets added", [f"{name}: {', '.join(pins)}" for name, pins in changes["nets_added"].items()])
    section("nets removed", [f"{name}: {', '.join(pins)}" for name, pins in changes["nets_removed"].items()])
    section("nets changed", [f"{row['net']}: " + ", ".join([f"+{pin}" for pin in row["pins_added"]] + [f"-{pin}" for pin in row["pins_removed"]])
                             for row in changes["nets_changed"]])
    section("BOM lines changed", [f"{row['comment']} [{row['footprint']}]: {row['before']} -> {row['after']}" for row in changes["bom_changed"]])
    if changes["board_changed"]:
        lines.append("board changed: " + ", ".join(changes["board_changed"]))
    if changes["classes_changed"]:
        lines.append("net/component classes changed")
    if changes["project_parameters_changed"]:
        lines.append("project parameters changed")
    return lines


# --------------------------------------------------------------------------- git revisions

def checkout(project: Path, revision: str, cache_root: Path) -> Path:
    """The project folder as it was at ``revision``, written under ``cache_root`` (reused per commit).

    Git LFS pointers are resolved with ``git lfs smudge``; returns the .PrjPcb path in the copy.
    """
    project = project.expanduser().resolve()
    root = Path(_git(project.parent, "rev-parse", "--show-toplevel").strip())
    commit = _git(root, "rev-parse", f"{revision}^{{commit}}").strip()
    relative_dir = project.parent.relative_to(root)
    target = cache_root / commit[:12] / relative_dir
    marker = target / ".etch-checkout-complete"
    if marker.is_file():
        return target / project.name
    names = [line for line in _git(root, "ls-tree", "-r", "--name-only", commit, "--", str(relative_dir)).splitlines() if line]
    if not any(name.endswith("/" + project.name) or name == project.name for name in names):
        raise ValueError(f"{project.name} does not exist at {revision}")
    for name in names:
        blob = subprocess.run(["git", "cat-file", "blob", f"{commit}:{name}"], cwd=root, capture_output=True, check=True).stdout
        if blob.startswith(b"version https://git-lfs.github.com/spec/"):
            blob = subprocess.run(["git", "lfs", "smudge", "--", name], cwd=root, input=blob, capture_output=True, check=True).stdout
        destination = cache_root / commit[:12] / name
        destination.parent.mkdir(parents=True, exist_ok=True)
        destination.write_bytes(blob)
    marker.write_text(commit + "\n")
    return target / project.name


def _git(cwd: Path, *arguments: str) -> str:
    return subprocess.run(["git", *arguments], cwd=cwd, capture_output=True, text=True, check=True).stdout
