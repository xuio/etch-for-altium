from __future__ import annotations

"""Canonical schematic-symbol, component and library-release IR contracts."""

from copy import deepcopy
from dataclasses import asdict
import hashlib
import json
import math
from pathlib import Path, PurePosixPath
import re
import unicodedata
from typing import Any

from .ecad_ir import Issue, _issue
from .ir_namespace import canonical_id, matches


SYMBOL_SCHEMA = "org.etch.symbol"
COMPONENT_SCHEMA = "org.etch.component"
RELEASE_SCHEMA = "org.etch.library-release"
VERSION = "0.1.0"
HASH_RE = re.compile(r"^sha256:[0-9a-f]{64}$")
ID_RE = re.compile(r"^[a-z][a-z0-9._-]{0,127}$")
PIN_TYPES = {"input", "output", "bidirectional", "passive", "power", "open-collector",
             "open-emitter", "hi-z", "unspecified"}
SIDES = {"left", "right"}
POWER_NAMES = re.compile(r"^(VCC|VDD|VIN|VBAT|AVDD|DVDD|PVDD|VREF|VOUT|GND|AGND|DGND|PGND)")


def _normalize_value(value: Any, *, root: bool = False) -> Any:
    if isinstance(value, dict):
        return {str(key): _normalize_value(item) for key, item in sorted(value.items())
                if not (root and key == "content_hash")}
    if isinstance(value, list): return [_normalize_value(item) for item in value]
    if isinstance(value, str): return unicodedata.normalize("NFC", value)
    if isinstance(value, bool) or value is None or isinstance(value, int): return value
    if isinstance(value, float):
        if not math.isfinite(value) or not value.is_integer(): raise ValueError("library IR forbids non-integral numbers")
        return int(value)
    raise TypeError(f"unsupported library IR value: {type(value).__name__}")


def _canonical_value(document: dict) -> dict:
    value = _normalize_value(document, root=True)
    for key in ("parts", "pins", "graphics", "footprints", "components", "sourcing"):
        if isinstance(value.get(key), list) and all(isinstance(item, dict) for item in value[key]):
            value[key].sort(key=lambda item: str(item.get("id", item.get("name", ""))))
    return value


def canonical_bytes(document: dict) -> bytes:
    return (json.dumps(_canonical_value(document), ensure_ascii=False, sort_keys=True,
                       separators=(",", ":")) + "\n").encode("utf-8")


def content_hash(document: dict) -> str:
    return "sha256:" + hashlib.sha256(canonical_bytes(document)).hexdigest()


def canonical_document(document: dict) -> dict:
    value = _canonical_value(deepcopy(document)); value["content_hash"] = content_hash(value)
    return {key: value[key] for key in sorted(value)}


def load(path: str | Path) -> dict:
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def dump(path: str | Path, document: dict) -> None:
    target = Path(path); target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name(target.name + ".tmp")
    temporary.write_text(json.dumps(canonical_document(document), ensure_ascii=False,
                                    sort_keys=True, indent=2) + "\n", encoding="utf-8")
    temporary.replace(target)


def _ids(items: Any, path: str, issues: list[Issue]) -> dict[str, dict]:
    result = {}
    if not isinstance(items, list):
        _issue(issues, "error", "type", path, "must be an array"); return result
    for index, item in enumerate(items):
        identifier = item.get("id") if isinstance(item, dict) else None
        if not isinstance(identifier, str) or not ID_RE.fullmatch(identifier):
            _issue(issues, "error", "id", f"{path}[{index}].id", "stable lowercase ID required")
        elif identifier in result:
            _issue(issues, "error", "duplicate-id", f"{path}[{index}].id", identifier)
        else:
            result[identifier] = item
    return result


def _finish(document: dict, issues: list[Issue], **extra) -> dict:
    calculated = content_hash(document); supplied = document.get("content_hash")
    if supplied is not None and supplied != calculated:
        _issue(issues, "error", "content-hash", "$.content_hash", f"expected {calculated}")
    return {"valid": not any(item.severity == "error" for item in issues),
            "schema": document.get("schema"), "version": VERSION,
            "content_hash": calculated, "issues": [asdict(item) for item in issues], **extra}


def _bbox_by_part(document: dict) -> dict[int, tuple[int, int, int, int]]:
    return {int(item["part_id"]): tuple(item["body_bounds_mil"])
            for item in document.get("parts", []) if isinstance(item, dict) and
            isinstance(item.get("body_bounds_mil"), list) and len(item["body_bounds_mil"]) == 4}


def validate_symbol(document: dict) -> dict:
    issues: list[Issue] = []
    if not matches(document.get("schema"), SYMBOL_SCHEMA): _issue(issues, "error", "schema", "$.schema", SYMBOL_SCHEMA)
    if document.get("version") != VERSION: _issue(issues, "error", "version", "$.version", VERSION)
    if document.get("units") != "mil": _issue(issues, "error", "units", "$.units", "integer mil required")
    name = document.get("name")
    if not isinstance(name, str) or not name: _issue(issues, "error", "name", "$.name", "required")
    elif re.search(r"-symbol(?:-\d+)?$", name, re.I):
        _issue(issues, "error", "symbol-suffix", "$.name", "released symbol names have no -Symbol suffix")
    parts = _ids(document.get("parts"), "$.parts", issues)
    pins = _ids(document.get("pins"), "$.pins", issues)
    _ids(document.get("graphics"), "$.graphics", issues)
    part_numbers = {item.get("part_id") for item in parts.values()}
    if part_numbers != set(range(1, len(part_numbers) + 1)):
        _issue(issues, "error", "part-sequence", "$.parts", "part_id values must be contiguous from 1")
    bboxes = _bbox_by_part(document); designators = set(); interfaces: dict[str, set[int]] = {}
    pins_by_part: dict[int, list[dict]] = {}
    symbol_kind = document.get("symbol_kind", "chip")
    for identifier, pin in pins.items():
        path = f"$.pins[{identifier}]"; designator = str(pin.get("designator", ""))
        if not designator: _issue(issues, "error", "designator", path, "required")
        elif designator in designators: _issue(issues, "error", "duplicate-designator", path, designator)
        designators.add(designator)
        pin_name = pin.get("name")
        if not isinstance(pin_name, str) or not pin_name or pin_name != pin_name.upper():
            _issue(issues, "error", "uppercase-pin-name", path + ".name", "pin names must be uppercase")
        if not isinstance(pin.get("original_name"), str) or not pin["original_name"]:
            _issue(issues, "error", "original-pin-name", path + ".original_name", "datasheet name required")
        part = pin.get("part_id"); side = pin.get("side"); length = pin.get("length_mil")
        if part not in part_numbers: _issue(issues, "error", "part-ref", path + ".part_id", str(part))
        if side not in SIDES: _issue(issues, "error", "pin-side", path + ".side", "left or right required")
        if pin.get("electrical_type") not in PIN_TYPES:
            _issue(issues, "error", "electrical-type", path + ".electrical_type", str(pin.get("electrical_type")))
        if length not in {100, 200, 300}: _issue(issues, "error", "pin-length", path + ".length_mil", "100, 200 or 300")
        if symbol_kind == "passive-glyph" and length != 100:
            _issue(issues, "error", "passive-pin-length", path, "direct blue-line passive glyphs use 100 mil")
        if symbol_kind != "passive-glyph" and length == 100:
            _issue(issues, "error", "boxed-pin-length", path, "boxed symbols use 200 mil, except reviewed dense 300 mil")
        if not (isinstance(pin.get("at_mil"), list) and len(pin["at_mil"]) == 2 and
                all(isinstance(value, int) and value % 100 == 0 for value in pin["at_mil"])):
            _issue(issues, "error", "pin-grid", path + ".at_mil", "pins must be on the 100 mil grid")
        interface = pin.get("interface")
        if interface: interfaces.setdefault(interface, set()).add(part)
        pins_by_part.setdefault(part, []).append(pin)
        if part in bboxes and isinstance(pin.get("at_mil"), list):
            left, bottom, right, top = bboxes[part]
            expected_x = left if side == "left" else right
            if pin["at_mil"][0] != expected_x:
                _issue(issues, "error", "pin-edge", path + ".at_mil", f"{side} pins terminate at body edge")
            if not (bottom <= pin["at_mil"][1] <= top):
                _issue(issues, "error", "pin-height", path + ".at_mil", "pin outside body height")
    for interface, owner_parts in interfaces.items():
        if len(owner_parts) > 1:
            _issue(issues, "error", "interface-atomicity", "$.pins", f"{interface} is split across parts {sorted(owner_parts)}")

    dense = [pin for pin in pins.values() if pin.get("designator") != "DAP" and
             ((str(pin.get("designator", "")).isdigit() and int(pin["designator"]) > 199) or
              (not str(pin.get("designator", "")).isdigit() and len(str(pin.get("designator", ""))) >= 3))]
    for pin in pins.values():
        if pin.get("length_mil") == 300 and (len(dense) < 3 or len(dense) * 5 < len(pins)):
            _issue(issues, "error", "dense-pin-exception", "$.pins", "300 mil requires a significant long-designator population")
            break

    for part_id, group in pins_by_part.items():
        group = sorted(group, key=lambda item: -item.get("at_mil", [0, 0])[1])
        part = next((item for item in parts.values() if item.get("part_id") == part_id), {})
        power_only = part.get("kind") == "power"
        if not power_only and any(pin.get("side") not in SIDES for pin in group):
            _issue(issues, "error", "chip-pin-side", f"$.parts[{part_id}]", "chips use left/right only")
        dap = [pin for pin in group if pin.get("name") == "DAP"]
        grounds = [pin for pin in group if str(pin.get("name", "")).endswith("GND") or pin.get("name") in {"GND", "AGND", "DGND", "PGND"}]
        if dap:
            if len(dap) != 1 or dap[0].get("side") != "left" or any(dap[0]["at_mil"][1] >= pin["at_mil"][1] for pin in grounds if pin is not dap[0]):
                _issue(issues, "error", "dap-position", f"$.parts[{part_id}]", "DAP must be final lower-left below GND")
        if power_only:
            positive = [pin for pin in group if re.match(r"^(VCC|VDD|VIN|VBAT|AVDD|DVDD|PVDD)", pin.get("name", ""))]
            if positive and grounds and (any(pin["side"] != "left" for pin in positive) or any(pin["side"] != "right" for pin in grounds)):
                _issue(issues, "error", "power-side", f"$.parts[{part_id}]", "mixed power-only units use VCC left, GND right")
        elif group:
            positive = [pin for pin in group if re.match(r"^(VCC|VDD|VIN|VBAT|AVDD|DVDD|PVDD)", pin.get("name", ""))]
            ground = [pin for pin in group if "GND" in pin.get("name", "")]
            if positive and max(pin["at_mil"][1] for pin in positive) != max(pin["at_mil"][1] for pin in group):
                _issue(issues, "error", "vcc-top", f"$.parts[{part_id}]", "VCC/VDD pins belong at the top")
            if ground and min(pin["at_mil"][1] for pin in ground) != min(pin["at_mil"][1] for pin in group if pin.get("name") != "DAP"):
                _issue(issues, "error", "gnd-bottom", f"$.parts[{part_id}]", "GND pins belong at the bottom")
        nc_positions = [index for index, pin in enumerate(group) if pin.get("name") == "NC"]
        if nc_positions and nc_positions != list(range(min(nc_positions), max(nc_positions) + 1)):
            _issue(issues, "error", "nc-group", f"$.parts[{part_id}]", "NC pins must form one contiguous group")
        domains: dict[str, set[str]] = {}
        for pin in group:
            domain = pin.get("power_domain")
            if domain and POWER_NAMES.match(pin.get("name", "")):
                domains.setdefault(domain, set()).add("gnd" if "GND" in pin["name"] else "vcc")
        for domain, kinds in domains.items():
            if kinds != {"vcc", "gnd"} and len(domains) > 1:
                _issue(issues, "warning", "unbalanced-power-domain", f"$.parts[{part_id}]", f"{domain} has {sorted(kinds)} only")
        rails: dict[str, list[dict]] = {}
        for pin in group:
            if pin.get("rail_id"): rails.setdefault(pin["rail_id"], []).append(pin)
        for rail_id, members in rails.items():
            if len({pin["name"] for pin in members}) != 1:
                _issue(issues, "error", "rail-name", f"$.parts[{part_id}]", f"rail {rail_id} pins must share one name")
        ordered_rails = sorted(((max(pin["at_mil"][1] for pin in members), min(pin["at_mil"][1] for pin in members), rail)
                                for rail, members in rails.items()), reverse=True)
        for (_, lower, rail_a), (upper, _, rail_b) in zip(ordered_rails, ordered_rails[1:]):
            if lower - upper < 200:
                _issue(issues, "error", "rail-gap", f"$.parts[{part_id}]", f"{rail_a}/{rail_b} require one free 100 mil row")
        pairs: dict[str, list[dict]] = {}
        for pin in group:
            if pin.get("pair_id"): pairs.setdefault(pin["pair_id"], []).append(pin)
        for pair_id, members in pairs.items():
            if len(members) != 2 or {pin.get("polarity") for pin in members} != {"p", "n"} or abs(members[0]["at_mil"][1] - members[1]["at_mil"][1]) != 100:
                _issue(issues, "error", "differential-pair", f"$.parts[{part_id}]", f"{pair_id} must be adjacent P/N pins")
            others = [pin for pin in group if pin.get("pair_id") != pair_id]
            if others and min(abs(pin["at_mil"][1] - other["at_mil"][1]) for pin in members for other in others) < 200:
                _issue(issues, "error", "differential-gap", f"$.parts[{part_id}]", f"{pair_id} requires one free 100 mil row")
        for interface in {pin.get("interface") for pin in group if (pin.get("interface") or "").startswith("DDR")}:
            interface_pins = sorted((pin for pin in group if pin.get("interface") == interface), key=lambda pin: -pin["at_mil"][1])
            rank = {"clock": 0, "special": 1, "address": 2, "data": 3}
            sequence = [rank.get(pin.get("functional_group"), 99) for pin in interface_pins]
            if sequence != sorted(sequence):
                _issue(issues, "error", "ddr-order", f"$.parts[{part_id}]", f"{interface}: clock, special, address, data required")
            if any(pin.get("name") == "ZQ" and pin.get("side") != "left" for pin in interface_pins):
                _issue(issues, "error", "zq-side", f"$.parts[{part_id}]", "ZQ must be on the left for resistor routing")

    for item in document.get("parts", []):
        bounds = item.get("body_bounds_mil", [])
        if not (isinstance(bounds, list) and len(bounds) == 4 and all(isinstance(value, int) for value in bounds)):
            _issue(issues, "error", "body-bounds", "$.parts", "integer [left,bottom,right,top] required"); continue
        from .symbol_style import rules as _style_rules
        style_rules = _style_rules()
        width, height = bounds[2] - bounds[0], bounds[3] - bounds[1]
        if width <= 0 or height <= 0 or width > style_rules.max_terminal_width or height > style_rules.max_height:
            _issue(issues, "error", "a3-envelope", "$.parts", f"part {item.get('part_id')} is {width}x{height} mil")
        if height > style_rules.fit_height and not item.get("atomic_height_exception"):
            _issue(issues, "error", "fit-height", "$.parts",
                   f"height over {style_rules.fit_height} mil requires named atomic exception")
        part_pins = pins_by_part.get(item.get("part_id"), [])
        # Label room from the shared style estimate (docs/SYMBOL-STYLE.md); glyphs hide their pin names.
        if symbol_kind != "passive-glyph":
            from .symbol_style import body_width
            need = body_width([pin.get("name", "") for pin in part_pins if pin.get("side") == "left"],
                              [pin.get("name", "") for pin in part_pins if pin.get("side") == "right"])
            if width < need:
                _issue(issues, "error", "label-overflow", "$.parts", f"part {item.get('part_id')} body too narrow for labels")
            elif width > need:
                _issue(issues, "warning", "excessive-width", "$.parts", f"part {item.get('part_id')} is wider than the smallest fit {need}")

    for graphic in document.get("graphics", []):
        if graphic.get("type") == "rectangle":
            from .symbol_style import rules as _style_rules
            sr = _style_rules()
            if graphic.get("line_color") != sr.body_line or graphic.get("fill_color") != sr.body_fill or graphic.get("line_width") != sr.body_stroke:
                _issue(issues, "error", "body-style", "$.graphics",
                       f"boxed bodies require {sr.body_line}/{sr.body_fill}/{sr.body_stroke}")
        elif symbol_kind == "passive-glyph" and graphic.get("color") != _style_rules().glyph:
            _issue(issues, "error", "glyph-style", "$.graphics", "direct passive glyphs use blue lines")
    return _finish(document, issues, part_count=len(parts), pin_count=len(pins))


def _safe_ref(path: Any) -> bool:
    return isinstance(path, str) and bool(path) and not PurePosixPath(path).is_absolute() and ".." not in PurePosixPath(path).parts


def validate_component(document: dict, *, root: str | Path | None = None) -> dict:
    issues: list[Issue] = []
    if not matches(document.get("schema"), COMPONENT_SCHEMA): _issue(issues, "error", "schema", "$.schema", COMPONENT_SCHEMA)
    if document.get("version") != VERSION: _issue(issues, "error", "version", "$.version", VERSION)
    for key in ("id", "name", "manufacturer", "mpn", "designator_prefix"):
        if not isinstance(document.get(key), str) or not document[key]: _issue(issues, "error", "required", f"$.{key}", "non-empty string required")
    if re.search(r"-symbol(?:-\d+)?$", str(document.get("name", "")), re.I):
        _issue(issues, "error", "component-name", "$.name", "component name must equal released symbol identity")
    symbol = document.get("symbol", {})
    if not _safe_ref(symbol.get("path")) or not HASH_RE.fullmatch(str(symbol.get("content_hash", ""))):
        _issue(issues, "error", "symbol-ref", "$.symbol", "safe path and sha256 content hash required")
    footprints = document.get("footprints")
    if not isinstance(footprints, list) or not footprints:
        _issue(issues, "error", "footprint", "$.footprints", "at least one footprint required")
        footprints = []
    for index, footprint in enumerate(footprints):
        if not footprint.get("name") or not _safe_ref(footprint.get("path")) or not HASH_RE.fullmatch(str(footprint.get("content_hash", ""))):
            _issue(issues, "error", "footprint-ref", f"$.footprints[{index}]", "name, safe path and hash required")
    sourcing = document.get("sourcing", [])
    if not sourcing or not any(item.get("channel") in {"jlc-direct", "jlc-global"} and item.get("status") in {"available", "qualified"} for item in sourcing):
        _issue(issues, "error", "jlc-sourcing", "$.sourcing", "JLC direct or global qualified source required")
    if isinstance(document.get("category"), str) and isinstance(document.get("designator_prefix"), str):
        from .symbol_style import rules as _style_rules
        wrong = _style_rules().prefix_finding(document["category"], document["designator_prefix"])
        if wrong: _issue(issues, "warning", "designator-prefix", "$.designator_prefix", wrong)
    parameters = document.get("parameters", {})
    if document.get("category") == "resistor" and parameters.get("tolerance") not in {None, "1%"} and not parameters.get("display_tolerance"):
        _issue(issues, "error", "resistor-display", "$.parameters", "non-1% resistor tolerance must display")
    if document.get("category") == "capacitor":
        if not parameters.get("voltage") or not parameters.get("display_voltage"):
            _issue(issues, "error", "capacitor-voltage", "$.parameters", "capacitor voltage must display")
        if parameters.get("quality") == "special" and not (parameters.get("display_dielectric") and parameters.get("display_tolerance")):
            _issue(issues, "error", "capacitor-quality", "$.parameters", "special capacitors display dielectric and tolerance")
    if root is not None:
        base = Path(root)
        symbol_document = None; footprint_documents = []
        refs = [("$.symbol", symbol)] + [(f"$.footprints[{index}]", value) for index, value in enumerate(footprints)]
        for path, ref in refs:
            target = base / PurePosixPath(ref.get("path", ""))
            if not target.is_file(): _issue(issues, "error", "ref-missing", path, str(target)); continue
            actual = load(target)
            if content_hash(actual) != ref.get("content_hash"):
                _issue(issues, "error", "ref-hash", path, str(target))
            if path == "$.symbol": symbol_document = actual
            else: footprint_documents.append(actual)
        mapping = document.get("pin_map", [])
        if symbol_document is not None:
            symbol_pins = {str(pin["designator"]) for pin in symbol_document.get("pins", [])}
            mapped_pins = {str(item.get("symbol_pin")) for item in mapping if isinstance(item, dict)}
            if symbol_pins != mapped_pins:
                _issue(issues, "error", "pin-map", "$.pin_map", f"unmapped={sorted(symbol_pins-mapped_pins)} extra={sorted(mapped_pins-symbol_pins)}")
        if footprint_documents:
            pads = {str(item["designator"]) for footprint in footprint_documents for item in footprint.get("primitives", []) if item.get("type") == "pad"}
            missing = {str(item.get("footprint_pad")) for item in mapping} - pads
            if missing: _issue(issues, "error", "pin-map-pad", "$.pin_map", f"missing pads {sorted(missing)}")
    return _finish(document, issues, footprint_count=len(footprints), source_count=len(sourcing))


def validate_release(document: dict, *, root: str | Path | None = None) -> dict:
    issues: list[Issue] = []
    if not matches(document.get("schema"), RELEASE_SCHEMA): _issue(issues, "error", "schema", "$.schema", RELEASE_SCHEMA)
    if document.get("version") != VERSION: _issue(issues, "error", "version", "$.version", VERSION)
    components = document.get("components")
    if not isinstance(components, list) or not components: _issue(issues, "error", "components", "$.components", "non-empty array required"); components = []
    seen = set()
    for index, ref in enumerate(components):
        if ref.get("id") in seen: _issue(issues, "error", "duplicate-component", f"$.components[{index}]", str(ref.get("id")))
        seen.add(ref.get("id"))
        if not _safe_ref(ref.get("path")) or not HASH_RE.fullmatch(str(ref.get("content_hash", ""))):
            _issue(issues, "error", "component-ref", f"$.components[{index}]", "safe path and hash required"); continue
        if root is not None:
            target = Path(root) / PurePosixPath(ref["path"])
            if not target.is_file(): _issue(issues, "error", "ref-missing", f"$.components[{index}]", str(target)); continue
            component = load(target)
            if content_hash(component) != ref["content_hash"]: _issue(issues, "error", "ref-hash", f"$.components[{index}]", str(target))
            report = validate_component(component, root=Path(root))
            if not report["valid"]: _issue(issues, "error", "component-invalid", f"$.components[{index}]", ref.get("id", "?"))
    outputs = document.get("outputs", {})
    if not all(outputs.get(key) for key in ("schlib", "pcblib", "libpkg", "intlib")):
        _issue(issues, "error", "outputs", "$.outputs", "SchLib, PcbLib, LibPkg and IntLib names required")
    return _finish(document, issues, component_count=len(components))


def validate(document: dict, *, root: str | Path | None = None) -> dict:
    schema = canonical_id(document.get("schema"))
    if schema == SYMBOL_SCHEMA: return validate_symbol(document)
    if schema == COMPONENT_SCHEMA: return validate_component(document, root=root)
    if schema == RELEASE_SCHEMA: return validate_release(document, root=root)
    return {"valid": False, "schema": schema, "version": VERSION, "content_hash": content_hash(document),
            "issues": [asdict(Issue("error", "schema", "$.schema", "unknown library IR schema"))]}


def semantic_diff(before: dict, after: dict) -> dict:
    left, right = _canonical_value(before), _canonical_value(after)
    keys = {"parts", "pins", "graphics", "footprints", "components", "sourcing"}
    fields = [{"field": key, "before": left.get(key), "after": right.get(key)}
              for key in sorted((set(left) | set(right)) - keys) if left.get(key) != right.get(key)]
    collections = {}
    for key in sorted(keys):
        old = {str(item.get("id", item.get("name", index))): item for index, item in enumerate(left.get(key, []))}
        new = {str(item.get("id", item.get("name", index))): item for index, item in enumerate(right.get(key, []))}
        collections[key] = {"added": sorted(new.keys() - old.keys()), "removed": sorted(old.keys() - new.keys()),
                            "changed": [{"id": item, "before": old[item], "after": new[item]}
                                        for item in sorted(old.keys() & new.keys()) if old[item] != new[item]]}
    changed = bool(fields or any(value["added"] or value["removed"] or value["changed"] for value in collections.values()))
    return {"changed": changed, "before_hash": content_hash(before), "after_hash": content_hash(after),
            "fields": fields, "collections": collections}
