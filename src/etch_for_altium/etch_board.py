"""``etch board pull`` / ``etch board apply``: a PcbDoc's board setup as an editable JSON file.

The file (``<PcbDoc stem>.board-setup.json`` beside the PcbDoc) holds the stackup, design rules,
net/component classes, impedance profiles and drill pairs in the input shapes of the typed host
writers. ``apply`` reads the board again, compares section by section and calls only the writers
whose section changed:

* stackup -> ``pcb.stackup.apply`` (materials/thicknesses; a different layer count adds/removes copper layers)
* rules -> ``pcb.rules.apply`` (changed/new rules replaced; a rule missing from a present ``rules`` list is removed
  only when etch created it (its ``board-rule`` row in the project state, AUTH2) or the file names it under
  ``remove_rules``; native/user rules, Altium's default-named rules (unless named) and the last rule of a kind
  Altium re-creates stay: BOARD_RULE_KEPT_NATIVE). Each rule ``apply`` creates is recorded as a ``board-rule``
  row; the summary carries the new ``state_hash`` when the rows change.
* classes -> ``pcb.connectivity.plan``/``apply`` (upserts; classes are never deleted)
* impedance profiles -> ``pcb.impedance.apply`` (upserts; profiles are never deleted)
* drill pairs -> ``pcb.drill_pairs.apply`` (replace)

Rules of kinds the writer does not support are listed under ``unmanaged_rules`` for reference
and never touched.

``pull`` writes the short form (:func:`compact`): lengths with a unit (``"0.3mm"``), the dielectric
``thickness``, rule kinds with Altium's names (``Clearance``, ``MaxMinHoleSize``), and no defaults or
nulls. :func:`expand` turns it, the 1.8.0 form (``*_nm`` integers, kebab-case kinds) or any mix back
into the writers' input shape before anything is compared or sent.
"""
from __future__ import annotations

from copy import deepcopy
from decimal import Decimal, ROUND_HALF_UP
import hashlib
import json
import os
import re
import unicodedata
from pathlib import Path
from typing import Any, Callable

from . import etch_daily, etch_lengths
from .library_form import FormError, coords_to_mm
from .managed_bridge import ManagedBridge

SCHEMA = "org.etch.board-setup"
SECTIONS = ("stackup", "rules", "classes", "impedance_profiles", "drill_pairs")


def _result(value: dict) -> dict:
    return value.get("result", value)


# --------------------------------------------------------------------------- short form

#: The writers' rule kinds -> Altium's rule kind (``TRuleKind`` without ``eRule_``), which the file uses.
RULE_KINDS = {
    "clearance": "Clearance", "parallel-segment": "ParallelSegment", "width": "MaxMinWidth",
    "differential-pairs-routing": "DifferentialPairsRouting", "max-min-length": "MaxMinLength",
    "matched-lengths": "MatchedLengths", "daisy-chain-stub-length": "DaisyChainStubLength",
    "polygon-connect": "PolygonConnectStyle", "short-circuit": "ShortCircuit", "vias-under-smd": "ViasUnderSMD",
    "un-routed-net": "BrokenNets", "component-clearance": "ComponentClearance",
    "max-min-impedance": "MaxMinImpedance", "max-min-hole-size": "MaxMinHoleSize",
    "testpoint-style": "TestPointStyle", "assembly-testpoint-style": "AssyTestPointStyle",
    "testpoint-usage": "TestPointUsage", "assembly-testpoint-usage": "AssyTestPointUsage",
    "smd-to-corner": "SMDToCorner", "smd-to-plane": "SMDToPlane", "max-min-height": "MaxMinHeight",
    "minimum-annular-ring": "MinimumAnnularRing", "hole-to-hole-clearance": "HoleToHoleClearance",
    "net-antennae": "NetAntennae", "acute-angle": "AcuteAngle",
    "minimum-solder-mask-sliver": "MinimumSolderMaskSliver",
    "silk-to-solder-mask-clearance": "SilkToSolderMaskClearance", "silk-to-silk-clearance": "SilkToSilkClearance",
    "routing-via-style": "RoutingViaStyle", "plane-connect": "PowerPlaneConnectStyle", "plane-clearance": "PowerPlaneClearance",
    "board-outline-clearance": "BoardOutlineClearance",
}
_KIND_KEYS = {re.sub(r"[^a-z0-9]", "", spelling.lower()): writer
              for writer, altium in RULE_KINDS.items() for spelling in (writer, altium, "eRule_" + altium)}
CLASS_KINDS = {"upsert-net-class": "net", "upsert-component-class": "component"}
RULE_DEFAULTS = {"scope1": "All", "scope2": "All", "enabled": True, "comment": ""}
#: Lengths (nanometres in the writers' shape, ``*_nm``) by section; the file names them without ``_nm``.
_RULE_LENGTHS = frozenset({
    "air_gap", "amplitude", "board_edge_clearance", "expansion", "min_diameter", "max_diameter", "preferred_diameter", "component_clearance", "distance", "gap", "grid",
    "grid_tolerance", "horizontal_gap", "limit", "max_gap", "max_hole", "max", "max_size", "max_uncoupled",
    "max_width", "min_gap", "min_hole", "min", "min_size", "min_sliver", "min_spacing", "min_width", "preferred_gap",
    "preferred_hole", "preferred", "preferred_size", "preferred_width", "relief_width", "tolerance", "vertical_gap"})
_PROFILE_LENGTHS = frozenset({"trace_width", "trace_gap"})


def nm_to_coords(nm: int) -> int:
    return int((Decimal(nm) / Decimal("2.54")).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def coords_to_nm(coords: int) -> int:
    """Nanometres as the host writes them (``NativeUnits.CoordToNanometers``: rounded away from zero)."""
    return int((Decimal(coords) * Decimal("2.54")).quantize(Decimal(1), rounding=ROUND_HALF_UP))


def _length_out(nm: Any) -> str | None:
    """``"0.3mm"`` for a host nanometre value (the exact Altium coordinate it came from); None if not exact."""
    if not isinstance(nm, int) or isinstance(nm, bool):
        return None
    coords = nm_to_coords(nm)
    return coords_to_mm(coords) if coords_to_nm(coords) == nm else None


def _length_in(value: Any, field: str) -> int:
    """A book length (``"0.2mm"``, ``"8mil"``) in nm on Altium's grid; a bare number is refused (H170).

    Any JSON number (``0.2``, ``35``) or unitless text (``"0.2"``) is ``BARE_LENGTH``; other text goes through
    :func:`etch_lengths.parse_length` (whole nm or refused), then snaps to the nearest Altium coordinate, as the
    host stores it.
    """
    if isinstance(value, (int, float)) and not isinstance(value, bool):
        raise etch_lengths.LengthError("BARE_LENGTH", f"{field}: {value!r} has no unit; write e.g. '{value}mm' "
                                       "(the book takes lengths as strings with a unit)")
    return coords_to_nm(nm_to_coords(etch_lengths.parse_length(value, field)))


def _lengths_out(row: dict, names: frozenset[str], *, drop_null: bool = False) -> dict:
    out: dict = {}
    for key, value in row.items():
        name = key[:-3] if key.endswith("_nm") and key[:-3] in names else None
        if name is not None and value is None and drop_null:
            continue
        if name is not None and (short := _length_out(value)) is not None:
            out[name] = short
        else:
            out[key] = value
    return out


def _lengths_in(row: dict, names: frozenset[str], where: str, *, label: str = "") -> dict:
    out: dict = {}
    for key, value in row.items():
        if key in names:
            if key + "_nm" in row:
                raise FormError("FIELD_DUPLICATE", f"{where}{label}: both {key} and {key}_nm are set; keep one")
            out[key + "_nm"] = None if value is None else _length_in(value, f"{where}.{key}{label}")
        else:
            out[key] = value
    return out


def rule_kind(value: Any) -> Any:
    """The writer's kind for any accepted spelling (``Clearance``, ``eRule_Clearance``, ``clearance``)."""
    if not isinstance(value, str):
        return value
    return _KIND_KEYS.get(re.sub(r"[^a-z0-9]", "", value.lower()), value)


def compact(document: dict) -> dict:
    """The writers' shape (``pcb.board_setup.inspect``) -> the short file form ``etch board pull`` writes."""
    result = deepcopy(document)
    stackup = result.get("stackup") or []
    for index, layer in enumerate(stackup):
        layer.pop("layer_id", None)
        layer.pop("layer_kind", None)
        if layer.get("copper_thickness_nm") is None:
            layer.pop("copper_thickness_nm", None)
        if (short := _length_out(layer.get("copper_thickness_nm"))) is not None:
            del layer["copper_thickness_nm"]
            layer["copper_thickness"] = short
        dielectric = layer.get("dielectric")
        if dielectric is None:
            layer.pop("dielectric", None)
        elif isinstance(dielectric, dict) and (short := _length_out(dielectric.get("height_nm"))) is not None:
            del dielectric["height_nm"]
            dielectric["thickness"] = short
        stackup[index] = layer
    for rule in result.get("rules") or []:
        rule["kind"] = RULE_KINDS.get(rule.get("kind"), rule.get("kind"))
        for key, value in RULE_DEFAULTS.items():
            if rule.get(key) == value:
                rule.pop(key)
        if isinstance(rule.get("properties"), dict):
            rule["properties"] = _lengths_out(rule["properties"], _RULE_LENGTHS)
    for row in result.get("classes") or []:
        row["kind"] = CLASS_KINDS.get(row.get("kind"), row.get("kind"))
    result["impedance_profiles"] = [_lengths_out(row, _PROFILE_LENGTHS, drop_null=True) for row in result.get("impedance_profiles") or []]
    pairs = result.get("drill_pairs") or []
    one_stack = len({json.dumps(pair.get("substack_ids")) for pair in pairs}) == 1 and \
        all(isinstance(pair.get("substack_ids"), list) and len(pair["substack_ids"]) == 1 for pair in pairs)
    for pair in pairs:
        if pair.get("inverted") is False:
            pair.pop("inverted")
        if one_stack:
            pair.pop("substack_ids", None)
    return result


def expand(document: dict, current: dict | None = None) -> dict:
    """Any accepted file form -> the writers' shape. ``current`` (the board, writers' shape) supplies what the
    short form leaves out because the board defines it: stackup ``layer_id``/``layer_kind`` and a single-stack
    ``substack_ids``."""
    result = deepcopy(document)
    current = current or {}
    ids = {layer.get("name"): layer.get("layer_id") for layer in current.get("stackup") or [] if isinstance(layer, dict)}
    kinds = {layer.get("name"): layer.get("layer_kind") for layer in current.get("stackup") or []
             if isinstance(layer, dict) and isinstance(layer.get("layer_kind"), str)}
    for index, layer in enumerate(result.get("stackup") or []):
        if not isinstance(layer, dict):
            continue
        where = f"stackup[{index}]"
        layer = _lengths_in(layer, frozenset({"copper_thickness"}), where)
        if "layer_id" not in layer and layer.get("name") in ids:
            layer["layer_id"] = ids[layer["name"]]
        if "layer_kind" not in layer and layer.get("name") in kinds:
            layer["layer_kind"] = kinds[layer["name"]]
        layer.setdefault("copper_thickness_nm", None)
        dielectric = layer.get("dielectric")
        if isinstance(dielectric, dict) and "thickness" in dielectric:
            if "height_nm" in dielectric:
                raise FormError("FIELD_DUPLICATE", f"{where}.dielectric: both thickness and height_nm are set; keep one")
            dielectric["height_nm"] = _length_in(dielectric.pop("thickness"), f"{where}.dielectric.thickness")
        layer.setdefault("dielectric", None)
        result["stackup"][index] = layer
    for index, rule in enumerate(result.get("rules") or []):
        if not isinstance(rule, dict):
            continue
        rule["kind"] = rule_kind(rule.get("kind"))
        for key, value in RULE_DEFAULTS.items():
            rule.setdefault(key, value)
        if isinstance(rule.get("properties"), dict):
            rule["properties"] = _lengths_in(rule["properties"], _RULE_LENGTHS, f"rules[{index}].properties",
                                             label=f" (rule {rule.get('name')!r})")
    kinds = {short: writer for writer, short in CLASS_KINDS.items()}
    for row in result.get("classes") or []:
        if isinstance(row, dict) and isinstance(row.get("kind"), str):
            row["kind"] = kinds.get(row["kind"].lower(), row["kind"])
    profiles = []
    for index, row in enumerate(result.get("impedance_profiles") or []):
        if isinstance(row, dict):
            row = _lengths_in(row, _PROFILE_LENGTHS, f"impedance_profiles[{index}]")
            for key in ("trace_width_nm", "trace_gap_nm"):
                row.setdefault(key, None)
        profiles.append(row)
    if "impedance_profiles" in result:
        result["impedance_profiles"] = profiles
    stacks = {json.dumps(pair.get("substack_ids")) for pair in current.get("drill_pairs") or [] if isinstance(pair, dict)}
    single = json.loads(stacks.pop()) if len(stacks) == 1 else None
    for pair in result.get("drill_pairs") or []:
        if isinstance(pair, dict):
            pair.setdefault("inverted", False)
            if "substack_ids" not in pair and isinstance(single, list) and len(single) == 1:
                pair["substack_ids"] = list(single)
    return result


def default_file(pcb: Path) -> Path:
    return pcb.with_name(pcb.stem + ".board-setup.json")


def to_file(inspected: dict, pcb_name: str) -> dict:
    """The file document from a ``pcb.board_setup.inspect`` result."""
    return {"schema": SCHEMA, "version": inspected.get("version", "1.0.0"), "pcb": pcb_name,
            **{section: inspected.get(section) or [] for section in SECTIONS},
            "unmanaged_rules": inspected.get("unmanaged_rules") or []}


def _by(rows: list[dict], key: str = "name") -> dict[str, dict]:
    return {str(row[key]): row for row in rows}


def same(a, b, key: str = "") -> bool:
    """Equal up to what a native save/reopen changes: ``*_nm`` values within 10 nm (the writers' own
    readback tolerance), int/float spelling, member order of classes, and rule scopes in stored (bare mil) vs
    unit-suffixed form of the same text."""
    if isinstance(a, dict) and isinstance(b, dict):
        return a.keys() == b.keys() and all(same(a[k], b[k], k) for k in a)
    if isinstance(a, list) and isinstance(b, list):
        if key == "members":
            a, b = sorted(a), sorted(b)
        return len(a) == len(b) and all(same(x, y, key) for x, y in zip(a, b))
    if isinstance(a, (int, float)) and isinstance(b, (int, float)) and not isinstance(a, bool) and not isinstance(b, bool):
        return abs(a - b) <= (10 if key.endswith("_nm") else 1e-9)
    if key in ("scope1", "scope2") and isinstance(a, str) and isinstance(b, str) and a != b:
        return _same_scope(a, b)
    return a == b


def _dielectric_view(dielectric: Any) -> Any:
    """A dielectric as the file states it: a read-back ``type`` 0 (Altium's eNoDielectric) is no dielectric (the
    null a source gives below the last copper layer), and ``is_stiffener`` false is the default a file leaves out."""
    if not isinstance(dielectric, dict):
        return dielectric
    if dielectric.get("type") == 0:
        return None
    return {key: value for key, value in dielectric.items() if not (key == "is_stiffener" and value is False)}


def _stackup_view(rows: Any) -> Any:
    if not isinstance(rows, list):
        return rows
    return [{**row, "dielectric": _dielectric_view(row.get("dielectric"))} if isinstance(row, dict) else row
            for row in rows]


def same_stackup(a: Any, b: Any) -> bool:
    """Two stackups (writers' shape) equal up to what the file does not state (BOARD-PLAN-CHECK1): absent
    ``is_stiffener`` = false, dielectric type 0 read back = null dielectric, plus everything :func:`same` allows.
    The plan and any pull-vs-source stackup compare use this one normalizer."""
    return same(_stackup_view(a), _stackup_view(b))


def check_priorities(old_rules: dict[str, dict], new_rules: dict[str, dict], remove: list[str]) -> None:
    """Refuse offline what ``pcb.rules.apply`` refuses only after its write started (RULE_PRIORITY_INVALID): a stated
    priority outside 1..n, n = the rules of that kind on the board after the apply (rules that stay included), or a
    priority stated twice within a kind."""
    kinds: dict[str, int] = {}
    for name in (set(old_rules) - set(remove)) | set(new_rules):
        kind = rule_kind((new_rules.get(name) or old_rules[name]).get("kind"))
        kinds[kind] = kinds.get(kind, 0) + 1
    taken: dict[tuple[str, int], str] = {}
    for name, rule in new_rules.items():
        priority = rule.get("priority")
        if priority is None:
            continue
        kind = rule_kind(rule.get("kind"))
        count = kinds[kind]
        if isinstance(priority, bool) or not isinstance(priority, int) or not 1 <= priority <= count:
            raise FormError("RULE_PRIORITY_INVALID", f"{name}: priority {priority} is outside 1..{count} (the {kind} "
                            f"rules on the board after the apply: {count})")
        if (kind, priority) in taken:
            raise FormError("RULE_PRIORITY_INVALID", f"{name}: priority {priority} is already given to "
                            f"{taken[(kind, priority)]} ({kind})")
        taken[(kind, priority)] = name


def _unranked(current: dict | None, desired: dict) -> dict | None:
    """The board row compared with a desired rule: without ``priority`` when the file gives none (the rule keeps
    its board priority), so only a stated priority plans a change."""
    if current is None or "priority" in desired:
        return current
    return {key: value for key, value in current.items() if key != "priority"}


#: What ``pcb.rules.apply`` (PcbRuleActions.cs) writes for a property the file leaves out: a rewrite resets it to
#: this value (RULE-COMPARE1; test_board_rule_compare checks the table against the C# fallbacks).
WRITER_DEFAULTS: dict[str, dict[str, Any]] = {
    "width": {"impedance_driven": False, "check_connected_copper": True},
    "differential-pairs-routing": {"impedance_driven": False},
    "short-circuit": {"allowed": False}, "vias-under-smd": {"allowed": False},
    "polygon-connect": {"connect_style": 0, "relief_entries": 4, "relief_angle": 0},
    "component-clearance": {"check_component_boundary": False, "do_not_check_without_3d_body": False,
                            "show_distances": False},
    "back-drilling": {"from_top": True, "from_bottom": False},
    "hole-to-hole-clearance": {"allow_stacked_micro_vias": False},
    "acute-angle": {"check_tracks_only": False},
    "routing-via-style": {"via_style": "through-hole"},
    "plane-connect": {"connect_style": "relief", "expansion_nm": 508000, "relief_width_nm": 254000,
                      "relief_entries": 4, "air_gap_nm": 254000},
    "testpoint-style": {"under_components": False, "use_grid": False},
    "assembly-testpoint-style": {"under_components": False, "use_grid": False},
    "testpoint-usage": {"valid": 1, "allow_multiple_on_net": False},
    "assembly-testpoint-usage": {"valid": 1, "allow_multiple_on_net": False},
}

#: Properties the writer leaves at the board value when the file does not state their trigger (the key, or for
#: the width impedances ``preferred_ohm``): never compared then.
WRITER_KEEPS: dict[str, dict[str, tuple[str, ...]]] = {
    "width": {"preferred_ohm": ("min_ohm", "preferred_ohm", "max_ohm")},
    "matched-lengths": {"style": ("style",)},
    "component-clearance": {"horizontal_gap_nm": ("horizontal_gap_nm",)},
    "silk-to-solder-mask-clearance": {"clearance_to_exposed_copper": ("clearance_to_exposed_copper",)},
}


def rule_view(current: dict | None, desired: dict, stack: list | None = None) -> tuple[dict | None, dict]:
    """A board rule and a desired rule as the rewrite would compare them (RULE-COMPARE1): the board row without
    ``priority`` when the file gives none (:func:`_unranked`) and without the properties the writer keeps when
    unstated (:data:`WRITER_KEEPS`); the desired row with each unstated property the board reports filled with the
    writer's default (:data:`WRITER_DEFAULTS`), so a board value equal to that default is no change and any other
    value is one (the rewrite resets it). The plan and any pull-vs-source rule compare use this one normalizer.
    ``stack`` is the board's stackup (inspect ``stackup``): Width rule layers are keyed through it (:func:`_width_layer_key`)."""
    current = _unranked(current, desired)
    if current is None:
        return None, desired
    kind = rule_kind(desired.get("kind"))
    stated = desired.get("properties") if isinstance(desired.get("properties"), dict) else {}
    board = current.get("properties") if isinstance(current.get("properties"), dict) else {}
    kept = {key for trigger, keys in WRITER_KEEPS.get(kind, {}).items() if trigger not in stated for key in keys}
    board = {key: value for key, value in board.items() if key not in kept}
    filled = {**{key: value for key, value in WRITER_DEFAULTS.get(kind, {}).items() if key in board}, **stated}
    if kind == "width":
        board, filled = _width_layers(board, stack), _width_layers(filled, stack)
    if "properties" in current:
        current = {**current, "properties": board}
    if "properties" in desired or filled:
        desired = {**desired, "properties": filled}
    return current, desired


def _width_layer_key(name: str, stack: list | None) -> str:
    """One key per board layer for a Width rule entry (BATCH-FIX4C): pcb.rules.apply resolves a layer by its stack
    name, a spelling of it, or TOPLAYER/BOTTOMLAYER/MIDLAYERn/INTERNALPLANEn (RenderLayerResolver.StackLayer, same
    order) and the export writes the stack name, so both forms map to the stackup's layer id ("#<id>"). A name the
    stackup does not resolve (or no stackup) keeps its upper-cased text."""
    key = re.sub(r"[^a-z0-9]", "", name.lower())
    rows = [row for row in stack or () if isinstance(row, dict) and isinstance(row.get("layer_id"), int)]
    for row in rows:
        if str(row.get("name") or "").strip().lower() == name.strip().lower():
            return f"#{row['layer_id']}"
    for row in rows:
        if re.sub(r"[^a-z0-9]", "", str(row.get("name") or "").lower()) == key:
            return f"#{row['layer_id']}"
    generic = re.fullmatch(r"(midlayer|internalplane)(\d{1,3})", key)
    token = {"toplayer": 1, "bottomlayer": 32}.get(key) or (
        (1 if generic.group(1) == "midlayer" else 38) + int(generic.group(2)) if generic else None)
    if token is not None and any(row["layer_id"] == token for row in rows):
        return f"#{token}"
    return name.strip().upper()


def _on_grid(value: Any) -> Any:
    """An nm length rounded to Altium's internal unit (1/10000 mil = 2.54 nm) as the host reads it back; other values
    unchanged."""
    if isinstance(value, int) and not isinstance(value, bool):
        return coords_to_nm(nm_to_coords(value))
    return value


def _width_layers(props: dict, stack: list | None = None) -> dict:
    """A Width rule's ``layers`` as {LAYER NAME: (min, preferred, max) nm} (BATCH-FIX4): an absent field takes this
    side's top-level value, an entry equal to the top-level values is dropped (it changes nothing) and an empty map
    drops the key, so the export's "<n>nm" entries and a book's mm entries compare equal. Unknown forms stay raw.
    Every value is on Altium's grid (1/10000 mil = 2.54 nm, :func:`nm_to_coords`), the top-level ones too, so a
    mil board's read-back (0.3 mm -> 299999 nm) and an unrounded nm value are one width (BATCH-FIX4E)."""
    layers = props.get("layers")
    if not isinstance(layers, list):
        return props
    top = tuple(_on_grid(props.get(field)) for field in ("min_nm", "preferred_nm", "max_nm"))
    out: dict = {}
    try:
        for entry in layers:
            if not isinstance(entry, dict) or not isinstance(entry.get("layer"), str):
                return props
            values = tuple(_length_in(entry[field], field) if entry.get(field) is not None else top[index]
                           for index, field in enumerate(("min", "preferred", "max")))
            if values != top:
                out[_width_layer_key(entry["layer"], stack)] = list(values)
    except etch_lengths.LengthError:
        return props
    rest = {key: value for key, value in props.items() if key != "layers"}
    if out:
        rest["layers"] = out
    return rest


def same_rule(current: dict | None, desired: dict, stack: list | None = None) -> bool:
    """True when rewriting ``desired`` over the board rule ``current`` changes nothing (:func:`rule_view`)."""
    return same(*rule_view(current, desired, stack))


def _same_scope(a: str, b: str) -> bool:
    """One region in two spellings: a pulled scope is Altium's stored form (bare mil), a source scope carries units
    (SCOPE-EMIT1); both normalized to bare mil (the design-plan normalizer, bare = mil on any board) and equal."""
    from .design_plan import _normalize_rule_scope
    left, right = _normalize_rule_scope(a, "mil"), _normalize_rule_scope(b, "mil")
    return left is not None and left == right


def _profile(row: dict) -> dict:
    return {key: value for key, value in row.items() if key != "uniform" and value is not None}


#: Altium's default rule per kind (writer kind -> the name it gives it). A kind left with no rule gets this rule
#: back on save/reopen (BOARD-RULES-KEEP1 probe, par5), so etch never removes the last rule of these kinds.
NATIVE_DEFAULT_RULES = {
    "assembly-testpoint-style": "AssemblyTestpoint", "assembly-testpoint-usage": "AssemblyTestPointUsage",
    "clearance": "Clearance", "component-clearance": "ComponentClearance",
    "differential-pairs-routing": "DiffPairsRouting", "testpoint-style": "FabricationTestpoint",
    "testpoint-usage": "FabricationTestPointUsage", "max-min-height": "Height", "max-min-hole-size": "HoleSize",
    "hole-to-hole-clearance": "HoleToHoleClearance", "minimum-solder-mask-sliver": "MinimumSolderMaskSliver",
    "net-antennae": "NetAntennae", "plane-clearance": "PlaneClearance", "plane-connect": "PlaneConnect",
    "polygon-connect": "PolygonConnect", "routing-via-style": "RoutingVias", "short-circuit": "ShortCircuit",
    "silk-to-silk-clearance": "SilkToSilkClearance", "silk-to-solder-mask-clearance": "SilkToSolderMaskClearance",
    "un-routed-net": "UnRoutedNet", "width": "Width", "board-outline-clearance": "BoardOutlineClearance",
}


def rule_key(name: Any) -> Any:
    """A rule name as Altium compares it (AUTH2F H1): case-insensitive (the host's OrdinalIgnoreCase: simple
    per-character upper case, NFC like the state file), so ``clearance`` and ``Clearance`` are one rule."""
    if not isinstance(name, str):
        return name
    return "".join(c if len(c.upper()) != 1 else c.upper() for c in unicodedata.normalize("NFC", name))


def _keyed(names) -> dict:
    return {rule_key(name): name for name in names}


def rule_identity(rule: dict) -> dict:
    """What a board-rule row fingerprints (AUTH2F M1): the writer kind and both scopes in stored form (bare mil), so
    the file form etch wrote and the pulled board form give the same fingerprint."""
    from .design_plan import _normalize_rule_scope

    def scope(value):
        normalized = _normalize_rule_scope(value, "mil") if isinstance(value, str) else None
        return normalized if normalized is not None else value
    return {"kind": rule_kind(rule.get("kind")), "scope1": scope(rule.get("scope1", "All")),
            "scope2": scope(rule.get("scope2", "All"))}


def _owned_names(old_rules: dict[str, dict], owned: dict[str, dict] | None,
                 warnings: list[str] | None = None) -> frozenset[str]:
    """Board rules etch created (AUTH2, H254): a project state row of this board with the rule's name (compared
    case-insensitively, :func:`rule_key`), kind and fingerprint (kind + scopes, AUTH2F M1). A rule renamed,
    re-kinded or re-scoped by hand (or deleted and made again by the user) is no longer etch's: it is kept and named
    by a BOARD_RULE_DRIFT warning."""
    from .project_state import board_rule_fingerprint
    board = _keyed(old_rules)
    mine, drift = set(), []
    for name, row in (owned or {}).items():
        on_board = board.get(rule_key(name))
        if on_board is None:
            continue
        rule = old_rules[on_board]
        prints = {board_rule_fingerprint(rule_identity(rule)), board_rule_fingerprint(rule)}
        if rule_kind(row.get("kind")) == rule_kind(rule.get("kind")) and row.get("fingerprint") in prints:
            mine.add(on_board)
        else:
            drift.append(on_board)
    if drift and warnings is not None:
        warnings.append("BOARD_RULE_DRIFT: rules etch created were changed on the board since (kind or scope), so "
                        f"they are kept as user rules: {', '.join(sorted(drift))}")
    return frozenset(mine)


def _case_renames(old_rules: dict[str, dict], new_rules: dict[str, dict], mine: frozenset[str]) -> dict[str, str]:
    """File rule name -> board rule name for names equal only up to case (AUTH2F H1: Altium matches rule names
    case-insensitively and renames the rule in place). Allowed only for a rule etch created (``mine``); a user rule
    or an Altium default is never adopted that way, so such a name is refused (RULE_NAME_CASE_CONFLICT)."""
    files = {}
    for name in new_rules:
        if rule_key(name) in files:
            raise ValueError(f"RULE_NAME_CASE_CONFLICT: the file declares {files[rule_key(name)]} and {name}; Altium "
                             "compares rule names case-insensitively, so they are one rule")
        files[rule_key(name)] = name
    board = _keyed(old_rules)
    renames, refused = {}, []
    for key, name in files.items():
        on_board = board.get(key)
        if on_board is None or on_board == name:
            continue
        if on_board in mine:
            renames[name] = on_board
        else:
            refused.append(f"{name} (board: {on_board})")
    if refused:
        raise ValueError("RULE_NAME_CASE_CONFLICT: file rules differ only in case from board rules etch did not "
                         f"create: {', '.join(refused)}. Altium compares rule names case-insensitively; use the "
                         "board's exact name to edit that rule, or another name for a new one")
    return renames


def _removable(old_rules: dict[str, dict], new_rules: dict[str, dict], warnings: list[str],
               named: frozenset[str] = frozenset(), owned: dict[str, dict] | None = None,
               mine: frozenset[str] | None = None) -> list[str]:
    """Board rules missing from the file that etch may remove (AUTH1, authority: etch never removes a native
    default it did not create). Kept, each named by a BOARD_RULE_KEPT_NATIVE warning:

    * Altium's own default rule of a kind (its default name, e.g. the catch-all ``PlaneConnect``), even when the
      file declares other rules of that kind, unless the file names it under ``remove_rules`` (BENCH1R 5H: removing
      the catch-all PlaneConnect left the GND plane unconnected);
    * one rule per default kind the file leaves without a rule: Altium re-creates its default rule there on
      save/reopen, so that rule stays (its default-named one if present, never one named under ``remove_rules``).

    AUTH1FIX S4: ``remove_rules`` naming every rule of such a kind is refused (Altium would re-create the default,
    so the removal could never settle), never dropped silently.

    AUTH2 (H254 authority): a rule missing from the file is removed only when etch created it (``owned``: the project
    state's board-rule rows) or the file names it under ``remove_rules``; every other rule is native or user-made and
    is kept (BOARD_RULE_KEPT_NATIVE). A state without rows for this board makes nothing removable that way."""
    kind_of = {name: rule_kind(rule.get("kind")) for name, rule in old_rules.items()}
    wanted = {rule_key(name) for name in new_rules}
    remove = {name for name in old_rules if rule_key(name) not in wanted}
    kept = {name for name in remove
            if rule_key(NATIVE_DEFAULT_RULES.get(kind_of[name])) == rule_key(name) and name not in named}
    remove -= kept
    mine = _owned_names(old_rules, owned) if mine is None else mine
    foreign = {name for name in remove if name not in named and name not in mine}
    remove -= foreign
    wanted_kinds = {rule_kind(rule.get("kind")) for rule in new_rules.values()}
    refused: list[str] = []
    for kind, default in NATIVE_DEFAULT_RULES.items():
        on_board = sorted(name for name in old_rules if kind_of[name] == kind)
        if kind in wanted_kinds or not on_board or any(name not in remove for name in on_board):
            continue   # the file declares this kind, or a rule of it stays on the board
        unnamed = [name for name in on_board if name not in named]
        if not unnamed:
            refused.append(f"{', '.join(on_board)} ({kind}; Altium re-creates {default})")
            continue
        keep = next((name for name in unnamed if rule_key(name) == rule_key(default)), unnamed[0])
        remove.discard(keep)
        kept.add(keep)
    if refused:
        raise ValueError("remove_rules names the last rule of a kind Altium re-creates on save/reopen, so it cannot "
                         f"be removed: {'; '.join(refused)}. Edit it under rules instead, or declare another rule of "
                         "that kind")
    # AUTH1FIX3 N5: "last" = every other rule of its kind is NAMED under remove_rules; a sibling removed only because
    # the file left it out would be kept instead if this one were named, so the remove_rules advice applies there
    last = {name for name in kept if kind_of[name] not in wanted_kinds
            and all(other in named for other in old_rules if other != name and kind_of[other] == kind_of[name])}
    parts = []
    if kept - last:
        parts.append("Altium's default rules left out of the file are kept (name one under remove_rules to remove "
                     f"it): {', '.join(sorted(kept - last))}")
    if last:
        parts.append("the last rule of a kind Altium re-creates on save/reopen is kept (edit it instead; "
                     f"remove_rules cannot remove it): {', '.join(sorted(last))}")
    if foreign:
        parts.append("rules etch did not create are kept (native or user-made; name one under remove_rules to "
                     f"remove it): {', '.join(sorted(foreign))}")
        if not owned:
            parts.append("the project state records no rule etch created on this board (state from before etch "
                         "recorded rules, or none created yet), so nothing is removed without remove_rules")
    if parts:
        warnings.append("BOARD_RULE_KEPT_NATIVE: " + "; ".join(parts))
    return sorted(remove)


def _named_removals(desired: dict, old_rules: dict[str, dict], warnings: list[str]) -> frozenset[str]:
    """``remove_rules``: board rules the file names explicitly for removal (the only way to remove one of
    Altium's default rules). A name also declared under ``rules`` is refused; a name not on the board is already
    removed, so it is a reported no-op (AUTH1FIX S3: the second apply of the same file changes nothing)."""
    names = desired.get("remove_rules")
    if names is None:
        return frozenset()
    if not isinstance(names, list) or not all(isinstance(name, str) and name for name in names):
        raise ValueError("remove_rules must be a list of rule names")
    declared = {rule_key(rule.get("name")) for rule in desired.get("rules") or [] if isinstance(rule, dict)}
    both = sorted(name for name in set(names) if rule_key(name) in declared)
    if both:
        raise ValueError(f"remove_rules names rules the file also declares under rules: {', '.join(both)}")
    board = _keyed(old_rules)   # AUTH2F H1: a name matches the board rule case-insensitively
    absent = sorted(name for name in set(names) if rule_key(name) not in board)
    if absent:
        warnings.append(f"remove_rules: not on the board (already removed, nothing to do): {', '.join(absent)}")
    return frozenset(board[rule_key(name)] for name in names if rule_key(name) in board)


# NETCLASSPLAN1: the plugin plan's text for upsert-net-class enabled:false (ConnectivityActions.ValidateOperations)
NET_CLASS_ENABLED_MESSAGE = ("Altium keeps a net class's enabled state only for the session; the saved PcbDoc has no "
                             "field for it. Use rule scope instead (leave the class out of the rule's scope).")


def _refuse_disabled_net_classes(desired: dict) -> None:
    """NETCLASSPLAN1: a desired net class with ``enabled: false`` is refused before any section is planned, with the
    plugin's code and text (Altium does not save the enabled state); ``enabled: true`` and omitted pass."""
    for row in desired.get("classes") or []:
        if isinstance(row, dict) and row.get("kind") == "upsert-net-class" and row.get("enabled") is False:
            error = FormError("NET_CLASS_ENABLED_NOT_PERSISTED", NET_CLASS_ENABLED_MESSAGE)
            error.details = {"name": row.get("name"), "enabled": False}
            raise error


def _class_view(row: Any) -> Any:
    """NETCLASSEN1: a class row as compared; a missing ``enabled`` is the default true (pull omits it)."""
    return {**row, "enabled": row.get("enabled", True)} if isinstance(row, dict) else row


def plan(current: dict, desired: dict, owned: dict[str, dict] | None = None) -> dict:
    """Per-section writer calls that turn ``current`` into ``desired`` (any accepted file form; compared and
    sent in the writers' shape). A section absent from the file is left alone; an empty list removes what etch
    may remove (rules only; classes and impedance profiles are upserted). A stated rule priority the writer would
    refuse raises RULE_PRIORITY_INVALID here, before any write (:func:`check_priorities`). ``owned``: rule name ->
    project state row of the rules etch created on this board (AUTH2); only those (and ``remove_rules``) are removed."""
    desired = expand(desired, current)
    _refuse_disabled_net_classes(desired)
    changes: dict = {"warnings": []}
    if desired.get("rules"):
        from .rule_lint import width_ccc_warnings
        classes = {c.get("name"): c.get("members") or [] for c in desired.get("classes") or [] if isinstance(c, dict)}
        changes["warnings"] += width_ccc_warnings([r for r in desired["rules"] if isinstance(r, dict)],
                                                  net_classes=classes)
    if desired.get("stackup") and not same_stackup(desired["stackup"], current.get("stackup")):
        same_count = len(desired["stackup"]) == len(current.get("stackup") or [])
        if same_count and [layer.get("name") for layer in desired["stackup"]] != [layer.get("name") for layer in current["stackup"]]:
            raise ValueError("stackup layer names differ from the board at the same layer count: the typed writer edits "
                             "materials and thicknesses there; a topology change adds or removes copper layers (new rows "
                             "give their layer_kind, eV6_MidLayerN or eV6_InternalPlaneN)")
        changes["stackup"] = desired["stackup"]
    old_rules, new_rules = _by(current.get("rules") or []), _by(desired.get("rules") or [])
    named = _named_removals(desired, old_rules, changes["warnings"])
    if desired.get("remove_rules") and "rules" not in desired:
        raise ValueError("remove_rules needs the rules section (the rules the board keeps)")
    renames: dict[str, str] = {}
    if "rules" in desired:
        mine = _owned_names(old_rules, owned, changes["warnings"])
        renames = _case_renames(old_rules, new_rules, mine)
        # an etch-created rule renamed by case is the same rule (written in place, never also removed)
        old_rules = {next((new for new, old in renames.items() if old == name), name): rule
                     for name, rule in old_rules.items()}
        mine = frozenset(next((new for new, old in renames.items() if old == name), name) for name in mine)
        remove = _removable(old_rules, new_rules, changes["warnings"], named, owned, mine)
    else:
        remove = []
    check_priorities(old_rules, new_rules, remove)
    write = [rule for name, rule in new_rules.items()
             if name in renames or not same_rule(old_rules.get(name), rule, current.get("stackup"))]
    if write or remove:
        changes["rules"] = {"write": write, "remove": remove}
        if renames:
            changes["rules"]["renamed"] = {old: new for new, old in renames.items()}
    old_classes = _by(current.get("classes") or [])
    upserts = []
    for row in desired.get("classes") or []:
        old = old_classes.get(row["name"])
        if same(_class_view(old), _class_view(row)):
            continue
        if isinstance(old, dict) and old.get("enabled") is False and "enabled" not in row:
            row = {**row, "enabled": True}  # NETCLASSEN1: no `enabled` in the file = enabled; the writer leaves it unchanged
        upserts.append(row)
    if upserts:
        changes["classes"] = upserts
    board_only = sorted(set(old_classes) - set(_by(desired.get("classes") or [])))
    if board_only and "classes" in desired:
        changes["board_only"] = {"classes": board_only}
    old_profiles = {name: _profile(row) for name, row in _by(current.get("impedance_profiles") or []).items()}
    profiles = [_profile(row) for row in desired.get("impedance_profiles") or [] if not same(old_profiles.get(row["name"]), _profile(row))]
    if profiles:
        changes["impedance_profiles"] = profiles
    dropped = sorted(set(old_profiles) - set(_by(desired.get("impedance_profiles") or [])))
    if dropped and "impedance_profiles" in desired:
        changes["warnings"].append(f"impedance profiles are not deleted by etch board apply: {', '.join(dropped)}")
    if "drill_pairs" in desired and not same(desired["drill_pairs"], current.get("drill_pairs")):
        changes["drill_pairs"] = desired["drill_pairs"]
    return changes


def find_pcbdoc(local: Path, pcb: str | None, verb: str = "etch board") -> Path:
    """The local PcbDoc of a .PrjPcb: from the documents it declares (subfolders included).

    ``pcb`` picks one by file name or project-relative path (case-insensitive); errors list the PcbDocs found.
    """
    declared = [rel for rel in etch_daily._project_documents(local) if rel.lower().endswith(".pcbdoc")]
    if pcb:
        wanted = pcb.replace("\\", "/").strip("/").lower()
        found = [rel for rel in declared if rel.lower() == wanted or Path(rel).name.lower() == wanted]
    else:
        found = declared
    listing = ", ".join(declared) or "none"
    if len(found) != 1:
        what = f"no PcbDoc matches --pcb {pcb}" if pcb and not found else \
            f"{len(found)} PcbDoc files {'match --pcb ' + pcb if pcb else 'are declared'}"
        raise ValueError(f"{local.name}: {what} (declared PcbDocs: {listing}); pick one with --pcb NAME.PcbDoc "
                         f"or a project-relative path ({verb})")
    path = (local.parent / found[0]).resolve()
    if not path.is_file():
        raise ValueError(f"{local.name} declares {found[0]}, but {path} does not exist")
    return path


def _caller_dir() -> Path:
    """Where a host project's setup file goes by default: the caller's directory (``ETCH_CALLER_CWD`` from a wrapper
    that changed directory, else the cwd), since a host project has no local folder."""
    base = os.environ.get("ETCH_CALLER_CWD")
    if base and not Path(base).is_absolute():
        raise etch_daily.InputError("CALLER_CWD_INVALID", f"ETCH_CALLER_CWD must be an absolute directory: {base}")
    return Path(base) if base else Path.cwd()


def _host_pcbdoc(bridge: ManagedBridge, project: str, pcb: str | None, verb: str = "etch board") -> str:
    """The host PcbDoc of a host .PrjPcb: ``pcb`` as a host path, or project-relative; else the one the project lists."""
    if pcb:
        if etch_daily.is_native_path(pcb):
            return pcb
        return project.rsplit("\\", 1)[0] + "\\" + pcb.replace("/", "\\").strip("\\")
    from . import etch_ops
    return etch_ops._project_pcbdocs(bridge, project, verb=verb)[0]


def _resolve(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, pcb: str | None, *,
             allow_missing_libraries: bool = False) -> tuple[Path | None, str, str]:
    """(local PcbDoc, host project, host PcbDoc) for a local .PrjPcb, staging it; (None, project, host PcbDoc) for a
    host .PrjPcb (``C:\\...`` given on a Mac/Linux client), which is neither staged nor pulled back.

    ``allow_missing_libraries`` (read-only pull) stages without a locally missing library and warns;
    ``apply`` mutates the board and stays strict.
    """
    if not project.lower().endswith(".prjpcb"):
        raise ValueError("etch board takes the local or host .PrjPcb (use --pcb when it has several PcbDocs)")
    if etch_daily.is_host_path(project) and not etch_daily.is_local_file(project):
        return None, project, _host_pcbdoc(bridge, project, pcb)
    local = Path(project).expanduser().resolve()
    local_pcb = find_pcbdoc(local, pcb)
    staged = etch_daily.stage_project(stager, local, allow_missing_libraries=allow_missing_libraries)
    return local_pcb, staged["project"], etch_daily.slot_path(stager.settings, local_pcb)


def _pcb_name(local_pcb: Path | None, native_pcb: str) -> str:
    return local_pcb.name if local_pcb is not None else native_pcb.rsplit("\\", 1)[-1]


def _setup_file(local_pcb: Path | None, native_pcb: str) -> Path:
    if local_pcb is not None:
        return default_file(local_pcb)
    return _caller_dir() / default_file(Path(native_pcb.rsplit("\\", 1)[-1])).name


def pull(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
         out: Path | None = None) -> dict:
    local_pcb, _native_project, native_pcb = _resolve(bridge, stager, project, pcb, allow_missing_libraries=True)
    document = compact(to_file(_result(bridge.call("pcb.board_setup.inspect", {"path": native_pcb})),
                                _pcb_name(local_pcb, native_pcb)))
    target = out or _setup_file(local_pcb, native_pcb)
    target.write_text(json.dumps(document, indent=2) + "\n", encoding="utf-8")
    return {"file": str(target), **{section: len(document[section]) for section in SECTIONS},
            "unmanaged_rules": len(document["unmanaged_rules"])}


def apply(bridge: ManagedBridge, stager: etch_daily.Stager, project: str, *, pcb: str | None = None,
          setup: Path | None = None, dry_run: bool = False, log: Callable[[str], None] = lambda _line: None,
          expected_plan_hash: str | None = None) -> dict:
    """Applies the changed sections of the board-setup file. Every run plans afresh; the summary's ``plan_hash``
    covers the PcbDoc sha256 at plan time plus the planned changes. With ``expected_plan_hash`` (the hash a reviewed
    ``--dry-run`` printed) a PcbDoc or setup file changed since then refuses BOARD_PLAN_STALE before any write, and the
    first write is bound to the reviewed PcbDoc sha256 (the host refuses a later change)."""
    local_pcb, native_project, native_pcb = _resolve(bridge, stager, project, pcb)
    setup = setup or _setup_file(local_pcb, native_pcb)
    desired = json.loads(setup.read_text(encoding="utf-8"))
    if desired.get("schema") != SCHEMA:
        raise ValueError(f"{setup} is not an {SCHEMA} file (etch board pull writes one)")
    current = to_file(_result(bridge.call("pcb.board_setup.inspect", {"path": native_pcb})), _pcb_name(local_pcb, native_pcb))
    from .etch_board_place import BridgeHost
    host = BridgeHost(bridge, stager.settings, native_project)
    owned = host.board_rules(native_pcb)   # AUTH2: the rules etch created here
    changes = plan(current, desired, owned)
    planned_sha = stager.remote_sha256(native_pcb)
    summary: dict = {"file": str(setup), "pcb": native_pcb, "dry_run": dry_run, "warnings": changes.pop("warnings"),
                     "board_only": changes.pop("board_only", {}),
                     "changes": {section: _count(section, value) for section, value in changes.items()}, "applied": []}
    board = {rule_key(rule.get("name")) for rule in current.get("rules") or [] if isinstance(rule, dict)}
    stale = sorted(name for name in owned if rule_key(name) not in board)   # rows whose rule is gone (M1)
    summary["plan_hash"] = plan_hash(planned_sha, changes, stale)
    reviewed = expected_plan_hash.strip().lower() if expected_plan_hash else None
    summary["expected_plan_hash"] = reviewed
    if reviewed and not dry_run and reviewed != summary["plan_hash"]:
        raise ValueError(f"BOARD_PLAN_STALE: the board or {setup.name} changed since the reviewed plan "
                         f"(reviewed {reviewed}, now {summary['plan_hash']}); run --dry-run again and review it")
    if dry_run:
        return summary
    if stale and "rules" not in changes:   # every apply clears them, not only one that changes rules (AUTH2F M1)
        _record_rules(host, native_pcb, [], stale, summary)
    if not changes:
        return summary

    bound = [planned_sha] if reviewed else []   # the first write checks the reviewed PcbDoc sha256 host-side

    def sha() -> str:
        digest = bound.pop() if bound else stager.remote_sha256(native_pcb)
        if digest is None:
            raise ValueError(f"{native_pcb} is not on the host")
        return digest

    if "stackup" in changes:
        bridge.call("pcb.stackup.apply", {"path": native_pcb, "expected_sha256": sha(), "layers": changes["stackup"]})
        summary["applied"].append("stackup")
        log("stackup applied")
    if "rules" in changes:
        params = {"path": native_pcb, "expected_sha256": sha(), "allow_replace": True, "rules": changes["rules"]["write"]}
        if changes["rules"]["remove"]:
            params["remove"] = changes["rules"]["remove"]
        bridge.call("pcb.rules.apply", params)
        summary["applied"].append("rules")
        renamed = changes["rules"].get("renamed") or {}
        created = [{**rule, **rule_identity(rule)} for rule in changes["rules"]["write"]
                   if rule_key(rule.get("name")) not in board or rule.get("name") in renamed.values()]
        gone = sorted(set(changes["rules"]["remove"]) | set(renamed) | set(stale))
        _record_rules(host, native_pcb, created, gone, summary)
        log(f"rules: {len(changes['rules']['write'])} written, {len(changes['rules']['remove'])} removed")
    if "classes" in changes:
        expected = sha()
        planned = _result(bridge.call("pcb.connectivity.plan", {"path": native_pcb, "expected_sha256": expected,
                                                                "operations": changes["classes"]}))
        bridge.call("pcb.connectivity.apply", {"path": native_pcb, "expected_sha256": expected,
                                               "expected_plan_hash": planned["plan_hash"], "operations": changes["classes"]})
        summary["applied"].append("classes")
        log(f"classes: {len(changes['classes'])} upserted")
    if "impedance_profiles" in changes:
        if bound:   # impedance first: no sha256 parameter, so recheck the reviewed sha256 right before it
            if sha() != (stager.remote_sha256(native_pcb) or ""):
                raise ValueError("BOARD_PLAN_STALE: the board changed since the reviewed plan; run --dry-run again")
        native_hash = _result(bridge.call("pcb.inspect", {"path": native_pcb}))["native_state_hash"]
        bridge.call("pcb.impedance.apply", {"path": native_pcb, "expected_native_hash": native_hash,
                                            "profiles": changes["impedance_profiles"]})
        summary["applied"].append("impedance_profiles")
        log(f"impedance profiles: {len(changes['impedance_profiles'])} written")
    if "drill_pairs" in changes:
        bridge.call("pcb.drill_pairs.apply", {"path": native_pcb, "expected_sha256": sha(), "mode": "replace",
                                              "allow_replace": True, "pairs": changes["drill_pairs"]})
        summary["applied"].append("drill_pairs")
        log("drill pairs replaced")
    if local_pcb is not None:          # a host project has no local copy to pull back into
        summary["pulled"] = etch_daily.pull_project(stager, Path(project))
    if summary.get("state_error"):
        raise ValueError(summary["state_error"] + f" (applied: {', '.join(summary['applied']) or 'nothing'})")
    return summary


def plan_hash(pcb_sha256: str | None, changes: dict, stale: list[str]) -> str:
    """sha256 over the PcbDoc sha256 at plan time + the planned section changes + stale rule rows (BOARD_PLAN_STALE)."""
    body = json.dumps({"schema": "org.etch.board-setup-plan", "pcb_sha256": (pcb_sha256 or "").lower(),
                       "changes": changes, "stale_rules": stale}, sort_keys=True, separators=(",", ":"), default=str)
    return hashlib.sha256(body.encode("utf-8")).hexdigest()


def _record_rules(host, native_pcb: str, created: list[dict], gone: list[str], summary: dict) -> None:
    """Writes the board-rule rows after pcb.rules.apply (AUTH2F M2). A failure never passes silently: the later
    sections still run, then apply raises BOARD_RULE_STATE_NOT_RECORDED naming the rules and the recovery step."""
    try:
        state_hash = host.write_board_rules(native_pcb, created, gone)
    except Exception as error:   # noqa: BLE001 - reported below with the rules it concerns, never swallowed
        names = ", ".join(rule["name"] for rule in created) or "none"
        summary["state_error"] = (
            f"BOARD_RULE_STATE_NOT_RECORDED: the rules are on the board but the project state was not updated "
            f"({type(error).__name__}: {error}). Created, not recorded: {names}; rows to drop: {', '.join(gone) or 'none'}. "
            "Etch keeps unrecorded rules as user rules (never removes them). Recovery: fix the cause and apply again "
            "(drops the stale rows); to make etch own the created rules, apply once with them under remove_rules (and "
            "out of rules), then apply the file again: etch creates and records them")
        return
    if state_hash is not None:
        summary["state_hash"] = state_hash


def _count(section: str, value) -> int | dict:
    if section == "rules":
        return {"write": len(value["write"]), "remove": len(value["remove"])}
    return len(value) if isinstance(value, list) else 1


def format_apply(summary: dict) -> list[str]:
    board_only = [f"board-only {section} (kept; etch never deletes them): {', '.join(names)}"
                  for section, names in (summary.get("board_only") or {}).items()]
    if not summary.get("changes"):
        return (["board setup already matches " + summary["file"]] + board_only
                + [f"warning: {line}" for line in summary["warnings"]])
    verb = "would change" if summary["dry_run"] else "changed"
    lines = [f"{verb}: " + ", ".join(f"{section} {value}" for section, value in summary["changes"].items())]
    if summary.get("plan_hash"):
        if summary["dry_run"]:
            lines.append(f"  plan hash {summary['plan_hash']} (pass --expected-plan-hash to apply exactly this)")
        else:
            lines.append(f"  applied plan hash {summary['plan_hash']}")
            lines.append(f"  reviewed plan hash {summary['expected_plan_hash']} checked" if summary.get("expected_plan_hash") else
                         "  note: no reviewed plan hash checked (pass --expected-plan-hash from `etch board apply --dry-run`)")
    lines += board_only + [f"warning: {line}" for line in summary["warnings"]]
    return lines
