from __future__ import annotations

"""Canonical, dependency-free footprint ECAD intermediate representation.

The format deliberately uses integer nanometres and integer microdegrees.  It
is an authoring/diff contract, not an alternate renderer: Altium remains the
release oracle after import.
"""

from copy import deepcopy
from dataclasses import dataclass, asdict
import hashlib
import json
import math
from pathlib import Path, PurePosixPath
import re
import unicodedata
from typing import Any

from .ir_namespace import matches


SCHEMA = "org.etch.footprint"
VERSION = "0.2.0"
ID_RE = re.compile(r"^[a-z][a-z0-9._-]{0,127}$")
SHA_RE = re.compile(r"^[0-9a-f]{64}$")
LAYERS = {
    "copper.top", "copper.bottom", "copper.multilayer",
    "mask.top", "mask.bottom", "paste.top", "paste.bottom",
    "silkscreen.top", "silkscreen.bottom", "assembly.top", "assembly.bottom",
    "courtyard.top", "courtyard.bottom", "mechanical", "keepout",
}
SORTED_ID_COLLECTIONS = {"assets", "citations", "provenance", "padstacks", "primitives", "bodies"}


@dataclass(frozen=True)
class Issue:
    severity: str
    code: str
    path: str
    message: str


def _issue(items: list[Issue], severity: str, code: str, path: str, message: str) -> None:
    items.append(Issue(severity, code, path, message))


def _normalize(value: Any, key: str | None = None) -> Any:
    if isinstance(value, dict):
        return {str(k): _normalize(v, str(k)) for k, v in sorted(value.items())
                if k != "content_hash"}
    if isinstance(value, list):
        values = [_normalize(item) for item in value]
        if key in SORTED_ID_COLLECTIONS and all(isinstance(item, dict) and "id" in item
                                                for item in values):
            values.sort(key=lambda item: item["id"])
        return values
    if isinstance(value, str):
        return unicodedata.normalize("NFC", value)
    if isinstance(value, bool) or value is None or isinstance(value, int):
        return value
    if isinstance(value, float):
        if not math.isfinite(value) or not value.is_integer():
            raise ValueError("ECAD IR forbids non-integral or non-finite numbers")
        return int(value)
    raise TypeError(f"unsupported ECAD IR value type: {type(value).__name__}")


def canonical_document(document: dict) -> dict:
    result = _normalize(deepcopy(document))
    result["content_hash"] = content_hash(result)
    return _normalize_with_hash(result)


def _normalize_with_hash(document: dict) -> dict:
    # content_hash is the sole field excluded by _normalize; append it in
    # deterministic key order after normalizing everything else.
    value = _normalize(document)
    value["content_hash"] = document["content_hash"]
    return {key: value[key] for key in sorted(value)}


def canonical_bytes(document: dict) -> bytes:
    return (json.dumps(_normalize(document), ensure_ascii=False, sort_keys=True,
                       separators=(",", ":")) + "\n").encode("utf-8")


def content_hash(document: dict) -> str:
    return "sha256:" + hashlib.sha256(canonical_bytes(document)).hexdigest()


def load(path: str | Path) -> dict:
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def dump(path: str | Path, document: dict) -> None:
    target = Path(path)
    target.parent.mkdir(parents=True, exist_ok=True)
    payload = json.dumps(canonical_document(document), ensure_ascii=False,
                         sort_keys=True, indent=2) + "\n"
    temporary = target.with_name(target.name + ".tmp")
    temporary.write_text(payload, encoding="utf-8")
    temporary.replace(target)


def migrate(document: dict) -> tuple[dict, list[str]]:
    value = deepcopy(document)
    version = value.get("version")
    changes: list[str] = []
    if version == VERSION:
        return value, changes
    if version == "0.1.0":
        value["version"] = VERSION
        value.pop("content_hash", None)
        changes.append("version 0.1.0 -> 0.2.0 (native-property envelope and fill support)")
        return value, changes
    if version != "0.0.1":
        raise ValueError(f"no migration path from footprint IR version {version!r}")
    if value.get("units") == "nanometer":
        value["units"] = "nm"; changes.append("units nanometer -> nm")
    for primitive in value.get("primitives", []):
        if "rotation_deg" in primitive:
            primitive["rotation_udeg"] = int(primitive.pop("rotation_deg")) * 1_000_000
            changes.append(f"{primitive.get('id', '?')}: rotation_deg -> rotation_udeg")
    value["schema"] = SCHEMA
    value["version"] = VERSION
    value.pop("content_hash", None)
    return value, changes


def _validate_native_value(value: Any, path: str, issues: list[Issue]) -> None:
    """Validate deterministic values in the Altium-specific escape hatch.

    Native property names are intentionally not enumerated: AD adds properties
    between releases. Values remain integer/string/boolean/null containers so
    the IR never reintroduces floating-point or locale-dependent serialization.
    """
    if value is None or isinstance(value, str) or isinstance(value, bool) or (
            isinstance(value, int) and not isinstance(value, bool)):
        return
    if isinstance(value, list):
        for index, item in enumerate(value):
            _validate_native_value(item, f"{path}[{index}]", issues)
        return
    if isinstance(value, dict):
        for key, item in value.items():
            if not isinstance(key, str) or not key:
                _issue(issues, "error", "altium-property-name", path, "non-empty string key required")
            else:
                _validate_native_value(item, f"{path}.{key}", issues)
        return
    _issue(issues, "error", "altium-property-value", path,
           "native values must be integer, string, boolean, null, array or object; use nm/udeg integers")


def _validate_altium_extension(owner: dict, path: str, issues: list[Issue]) -> None:
    extension = owner.get("altium")
    if extension is None:
        return
    if not isinstance(extension, dict):
        _issue(issues, "error", "altium-extension", path + ".altium", "must be an object")
        return
    allowed = {"object_kind", "minimum_version", "round_trip_required", "properties"}
    unknown = sorted(set(extension) - allowed)
    if unknown:
        _issue(issues, "error", "altium-extension-field", path + ".altium", str(unknown))
    if not isinstance(extension.get("object_kind"), str) or not extension["object_kind"]:
        _issue(issues, "error", "altium-object-kind", path + ".altium.object_kind",
               "non-empty Altium interface/object kind required")
    if "minimum_version" in extension and not isinstance(extension["minimum_version"], str):
        _issue(issues, "error", "altium-version", path + ".altium.minimum_version", "string required")
    if "round_trip_required" in extension and not isinstance(extension["round_trip_required"], bool):
        _issue(issues, "error", "altium-round-trip", path + ".altium.round_trip_required", "boolean required")
    properties = extension.get("properties")
    if not isinstance(properties, dict):
        _issue(issues, "error", "altium-properties", path + ".altium.properties", "object required")
    else:
        _validate_native_value(properties, path + ".altium.properties", issues)


def _int_vector(value: Any, length: int) -> bool:
    return (isinstance(value, list) and len(value) == length and
            all(isinstance(item, int) and not isinstance(item, bool) for item in value))


def _shape_bbox(shape: dict, at: list[int], rotation_udeg: int = 0) -> tuple[int, int, int, int] | None:
    kind = shape.get("kind")
    if kind in {"rect", "roundrect", "oval", "octagon"} and _int_vector(shape.get("size_nm"), 2):
        x, y = at; width, height = shape["size_nm"]
        if width <= 0 or height <= 0:
            return None
        normalized = rotation_udeg % 360_000_000
        if normalized in {90_000_000, 270_000_000}:
            width, height = height, width
        elif normalized not in {0, 180_000_000}:
            angle = math.radians(normalized / 1_000_000)
            half_width, half_height = width / 2, height / 2
            extent_x = abs(half_width * math.cos(angle)) + abs(half_height * math.sin(angle))
            extent_y = abs(half_width * math.sin(angle)) + abs(half_height * math.cos(angle))
            return (math.floor(x - extent_x), math.floor(y - extent_y),
                    math.ceil(x + extent_x), math.ceil(y + extent_y))
        return x - width // 2, y - height // 2, x + (width + 1) // 2, y + (height + 1) // 2
    if kind == "circle" and isinstance(shape.get("diameter_nm"), int) and shape["diameter_nm"] > 0:
        diameter = shape["diameter_nm"]; x, y = at
        return x - diameter // 2, y - diameter // 2, x + (diameter + 1) // 2, y + (diameter + 1) // 2
    return None


def _expand(box: tuple[int, int, int, int], amount: int) -> tuple[int, int, int, int]:
    return box[0] - amount, box[1] - amount, box[2] + amount, box[3] + amount


def _overlap(a: tuple[int, int, int, int], b: tuple[int, int, int, int]) -> bool:
    return a[0] < b[2] and a[2] > b[0] and a[1] < b[3] and a[3] > b[1]


def _line_bbox(item: dict) -> tuple[int, int, int, int] | None:
    if not _int_vector(item.get("start_nm"), 2) or not _int_vector(item.get("end_nm"), 2):
        return None
    width = item.get("width_nm", 0)
    if not isinstance(width, int):
        return None
    radius = (width + 1) // 2
    xs = (item["start_nm"][0], item["end_nm"][0]); ys = (item["start_nm"][1], item["end_nm"][1])
    return min(xs) - radius, min(ys) - radius, max(xs) + radius, max(ys) + radius


def _arc_bbox(item: dict) -> tuple[int, int, int, int] | None:
    if not _int_vector(item.get("center_nm"), 2):
        return None
    radius = item.get("radius_nm"); width = item.get("width_nm")
    if not isinstance(radius, int) or not isinstance(width, int) or radius <= 0 or width <= 0:
        return None
    extent = radius + (width + 1) // 2; x, y = item["center_nm"]
    return x - extent, y - extent, x + extent, y + extent


def _arc_overlaps_box(item: dict, box: tuple[int, int, int, int]) -> bool:
    arc_box = _arc_bbox(item)
    if arc_box is None or not _overlap(arc_box, box):
        return False
    if abs(item.get("sweep_udeg", 0)) < 360_000_000:
        return True  # conservative until partial-arc angular clipping is implemented
    cx, cy = item["center_nm"]
    nearest_x = max(box[0], min(cx, box[2])); nearest_y = max(box[1], min(cy, box[3]))
    minimum = math.hypot(nearest_x - cx, nearest_y - cy)
    maximum = max(math.hypot(x - cx, y - cy)
                  for x in (box[0], box[2]) for y in (box[1], box[3]))
    half_width = item["width_nm"] / 2
    return maximum >= item["radius_nm"] - half_width and minimum <= item["radius_nm"] + half_width


def _contains(outer: tuple[int, int, int, int], inner: tuple[int, int, int, int]) -> bool:
    return (outer[0] <= inner[0] and outer[1] <= inner[1] and
            outer[2] >= inner[2] and outer[3] >= inner[3])


def validate(document: dict, *, asset_root: str | Path | None = None) -> dict:
    issues: list[Issue] = []
    if not isinstance(document, dict):
        return {"valid": False, "issues": [asdict(Issue("error", "type", "$", "document must be an object"))]}
    if not matches(document.get("schema"), SCHEMA):
        _issue(issues, "error", "schema", "$.schema", f"must equal {SCHEMA}")
    if document.get("version") != VERSION:
        _issue(issues, "error", "version", "$.version", f"must equal {VERSION}; migrate first")
    if document.get("units") != "nm":
        _issue(issues, "error", "units", "$.units", "canonical coordinates must use integer nm")
    if document.get("angle_units") != "udeg":
        _issue(issues, "error", "angle_units", "$.angle_units", "canonical angles must use integer microdegrees")
    for key in ("id", "name"):
        if not isinstance(document.get(key), str) or not document[key]:
            _issue(issues, "error", "required", f"$.{key}", "non-empty string required")
    if not _int_vector(document.get("origin_nm"), 2):
        _issue(issues, "error", "coordinate", "$.origin_nm", "two integer coordinates required")

    seen: set[str] = set()
    collections: dict[str, list] = {}
    for collection in SORTED_ID_COLLECTIONS:
        value = document.get(collection, [])
        if not isinstance(value, list):
            _issue(issues, "error", "type", f"$.{collection}", "must be an array")
            value = []
        collections[collection] = value
        for index, item in enumerate(value):
            path = f"$.{collection}[{index}]"
            identifier = item.get("id") if isinstance(item, dict) else None
            if not isinstance(identifier, str) or not ID_RE.fullmatch(identifier):
                _issue(issues, "error", "id", path + ".id", "stable lowercase ID required")
            elif identifier in seen:
                _issue(issues, "error", "duplicate-id", path + ".id", identifier)
            else:
                seen.add(identifier)

    citations = {item.get("id") for item in collections["citations"] if isinstance(item, dict)}
    for index, item in enumerate(collections["provenance"]):
        if not isinstance(item, dict):
            continue
        if item.get("classification") not in {"datasheet", "vendor", "ipc", "house", "generic", "inferred"}:
            _issue(issues, "error", "classification", f"$.provenance[{index}].classification",
                   "unknown dimension/provenance classification")
        for citation in item.get("citation_ids", []):
            if citation not in citations:
                _issue(issues, "error", "citation-ref", f"$.provenance[{index}].citation_ids", str(citation))

    asset_root = Path(asset_root) if asset_root is not None else None
    for index, asset in enumerate(collections["assets"]):
        if not isinstance(asset, dict):
            continue
        path = asset.get("path")
        if not isinstance(path, str) or PurePosixPath(path).is_absolute() or ".." in PurePosixPath(path).parts:
            _issue(issues, "error", "asset-path", f"$.assets[{index}].path", "relative safe path required")
        digest = asset.get("sha256")
        if not isinstance(digest, str) or not SHA_RE.fullmatch(digest):
            _issue(issues, "error", "asset-hash", f"$.assets[{index}].sha256", "64 lowercase hex characters required")
        if not asset.get("source_uri") or not asset.get("license"):
            _issue(issues, "error", "asset-provenance", f"$.assets[{index}]", "source_uri and license required")
        if asset_root is not None and isinstance(path, str):
            candidate = asset_root / PurePosixPath(path)
            if not candidate.is_file():
                _issue(issues, "error", "asset-missing", f"$.assets[{index}].path", str(candidate))
            elif isinstance(digest, str) and hashlib.sha256(candidate.read_bytes()).hexdigest() != digest:
                _issue(issues, "error", "asset-hash-mismatch", f"$.assets[{index}].sha256", str(candidate))

    padstacks = {item.get("id"): item for item in collections["padstacks"] if isinstance(item, dict)}
    for index, stack in enumerate(collections["padstacks"]):
        if not isinstance(stack, dict):
            continue
        shape = stack.get("copper")
        if not isinstance(shape, dict) or _shape_bbox(shape, [0, 0]) is None:
            _issue(issues, "error", "pad-shape", f"$.padstacks[{index}].copper", "supported copper shape required")
        elif shape.get("kind") == "roundrect":
            radius = shape.get("corner_radius_nm")
            if not isinstance(radius, int) or radius <= 0 or radius * 2 > min(shape["size_nm"]):
                _issue(issues, "error", "roundrect-radius", f"$.padstacks[{index}].copper.corner_radius_nm",
                       "must be positive and no greater than half the shorter side")
        drill = stack.get("drill")
        if drill is not None and (not isinstance(drill, dict) or
                                  not isinstance(drill.get("diameter_nm"), int) or drill["diameter_nm"] <= 0):
            _issue(issues, "error", "drill", f"$.padstacks[{index}].drill", "positive integer diameter required")
        if isinstance(drill, dict):
            if drill.get("shape", "round") not in {"round", "square", "slot"}:
                _issue(issues, "error", "drill-shape", f"$.padstacks[{index}].drill.shape",
                       "round, square or slot required")
            if drill.get("shape") == "slot" and not _int_vector(drill.get("slot_size_nm"), 2):
                _issue(issues, "error", "drill-slot", f"$.padstacks[{index}].drill.slot_size_nm",
                       "two integer dimensions required for a slot")
            if "rotation_udeg" in drill and (not isinstance(drill["rotation_udeg"], int) or
                                               isinstance(drill["rotation_udeg"], bool)):
                _issue(issues, "error", "angle", f"$.padstacks[{index}].drill.rotation_udeg",
                       "integer microdegrees required")
        _validate_altium_extension(stack, f"$.padstacks[{index}]", issues)

    pads: list[tuple[dict, tuple[int, int, int, int]]] = []
    designators: set[str] = set()
    for index, primitive in enumerate(collections["primitives"]):
        if not isinstance(primitive, dict):
            _issue(issues, "error", "type", f"$.primitives[{index}]", "must be an object"); continue
        layer = primitive.get("layer")
        if layer not in LAYERS:
            _issue(issues, "error", "layer", f"$.primitives[{index}].layer", str(layer))
        kind = primitive.get("type")
        if kind == "pad":
            stack_id = primitive.get("padstack_id"); stack = padstacks.get(stack_id)
            if stack is None:
                _issue(issues, "error", "padstack-ref", f"$.primitives[{index}].padstack_id", str(stack_id)); continue
            designator = primitive.get("designator")
            if not isinstance(designator, str) or not designator:
                _issue(issues, "error", "designator", f"$.primitives[{index}].designator", "required")
            elif designator in designators:
                _issue(issues, "error", "duplicate-designator", f"$.primitives[{index}].designator", designator)
            else:
                designators.add(designator)
            if not _int_vector(primitive.get("at_nm"), 2):
                _issue(issues, "error", "coordinate", f"$.primitives[{index}].at_nm", "two integers required")
            else:
                bbox = _shape_bbox(stack["copper"], primitive["at_nm"],
                                   primitive.get("rotation_udeg", 0))
                if bbox is not None:
                    pads.append((primitive, bbox))
        elif kind == "line":
            if _line_bbox(primitive) is None or primitive.get("width_nm", 0) <= 0:
                _issue(issues, "error", "line", f"$.primitives[{index}]", "integer endpoints and positive width required")
        elif kind == "arc":
            if (_arc_bbox(primitive) is None or not isinstance(primitive.get("start_udeg"), int) or
                    not isinstance(primitive.get("sweep_udeg"), int) or primitive.get("sweep_udeg") == 0):
                _issue(issues, "error", "arc", f"$.primitives[{index}]",
                       "integer center/radius/width/start/nonzero sweep required")
        elif kind == "region":
            vertices = primitive.get("vertices_nm")
            if not isinstance(vertices, list) or len(vertices) < 3 or not all(_int_vector(vertex, 2) for vertex in vertices):
                _issue(issues, "error", "region", f"$.primitives[{index}].vertices_nm",
                       "at least three integer coordinate pairs required")
            holes = primitive.get("holes_nm", [])
            if (not isinstance(holes, list) or any(not isinstance(hole, list) or len(hole) < 3 or
                    not all(_int_vector(vertex, 2) for vertex in hole) for hole in holes)):
                _issue(issues, "error", "region-holes", f"$.primitives[{index}].holes_nm",
                       "each hole requires at least three integer coordinate pairs")
        elif kind == "fill":
            if (not _int_vector(primitive.get("corner1_nm"), 2) or
                    not _int_vector(primitive.get("corner2_nm"), 2) or
                    primitive["corner1_nm"] == primitive["corner2_nm"]):
                _issue(issues, "error", "fill", f"$.primitives[{index}]",
                       "two distinct integer corner coordinates required")
        elif kind == "text":
            if (not isinstance(primitive.get("text"), str) or not primitive["text"] or
                    not _int_vector(primitive.get("at_nm"), 2) or
                    not isinstance(primitive.get("height_nm"), int) or primitive["height_nm"] <= 0 or
                    not isinstance(primitive.get("stroke_nm"), int) or primitive["stroke_nm"] <= 0):
                _issue(issues, "error", "text", f"$.primitives[{index}]",
                       "text, position, positive height and positive stroke required")
        elif kind not in {"arc", "region", "fill", "text"}:
            _issue(issues, "error", "primitive-type", f"$.primitives[{index}].type", str(kind))
        rotation = primitive.get("rotation_udeg", 0)
        if not isinstance(rotation, int) or isinstance(rotation, bool):
            _issue(issues, "error", "angle", f"$.primitives[{index}].rotation_udeg", "integer microdegrees required")
        for flag in ("locked", "keepout"):
            if flag in primitive and not isinstance(primitive[flag], bool):
                _issue(issues, "error", "primitive-flag", f"$.primitives[{index}].{flag}", "boolean required")
        if kind == "line":
            for cap in ("start_cap", "end_cap"):
                if cap in primitive and primitive[cap] not in {"round", "square"}:
                    _issue(issues, "error", "line-cap", f"$.primitives[{index}].{cap}",
                           "round or square required")
        if kind == "text":
            for flag in ("mirrored", "bold", "italic", "inverted"):
                if flag in primitive and not isinstance(primitive[flag], bool):
                    _issue(issues, "error", "text-flag", f"$.primitives[{index}].{flag}", "boolean required")
            for field in ("font", "justification"):
                if field in primitive and not isinstance(primitive[field], str):
                    _issue(issues, "error", "text-property", f"$.primitives[{index}].{field}", "string required")
        _validate_altium_extension(primitive, f"$.primitives[{index}]", issues)

    expected = document.get("invariants", {}).get("expected_pad_count")
    if isinstance(expected, int) and expected != len(pads):
        _issue(issues, "error", "pad-count", "$.invariants.expected_pad_count",
               f"expected {expected}, found {len(pads)}")
    pin1 = document.get("invariants", {}).get("pin1_designator")
    if pin1 is not None and pin1 not in designators:
        _issue(issues, "error", "pin1", "$.invariants.pin1_designator", f"missing pad {pin1}")

    clearance = document.get("rules", {}).get("min_silkscreen_to_copper_nm", 0)
    if not isinstance(clearance, int) or clearance < 0:
        _issue(issues, "error", "rule", "$.rules.min_silkscreen_to_copper_nm", "non-negative integer required")
        clearance = 0
    silk = []
    for index, item in enumerate(collections["primitives"]):
        if not isinstance(item, dict) or item.get("layer") not in {"silkscreen.top", "silkscreen.bottom"}:
            continue
        box = _line_bbox(item) if item.get("type") == "line" else _arc_bbox(item) if item.get("type") == "arc" else None
        if box is not None:
            silk.append((index, item, box))
    for pad, box in pads:
        expanded = _expand(box, clearance)
        for index, silk_item, silk_box in silk:
            collision = (_arc_overlaps_box(silk_item, expanded) if silk_item.get("type") == "arc"
                         else _overlap(expanded, silk_box))
            if collision:
                _issue(issues, "error", "silk-clearance", f"$.primitives[{index}]",
                       f"overlaps clearance around pad {pad.get('designator')}")

    invariants = document.get("invariants", {})
    courtyard = invariants.get("courtyard_bounds_nm")
    body_bounds = invariants.get("body_bounds_nm")
    if not _int_vector(courtyard, 4):
        _issue(issues, "error", "courtyard", "$.invariants.courtyard_bounds_nm",
               "[left,bottom,right,top] integer bounds required")
    elif courtyard[0] >= courtyard[2] or courtyard[1] >= courtyard[3]:
        _issue(issues, "error", "courtyard", "$.invariants.courtyard_bounds_nm", "bounds must have positive area")
    else:
        courtyard_box = tuple(courtyard)
        for pad, box in pads:
            if not _contains(courtyard_box, box):
                _issue(issues, "error", "courtyard-enclosure", "$.invariants.courtyard_bounds_nm",
                       f"does not enclose pad {pad.get('designator')}")
        if _int_vector(body_bounds, 4):
            body_box = tuple(body_bounds)
            if body_bounds[0] >= body_bounds[2] or body_bounds[1] >= body_bounds[3]:
                _issue(issues, "error", "body-bounds", "$.invariants.body_bounds_nm", "bounds must have positive area")
            elif not _contains(courtyard_box, body_box):
                _issue(issues, "error", "courtyard-enclosure", "$.invariants.courtyard_bounds_nm",
                       "does not enclose nominal body bounds")
        else:
            _issue(issues, "error", "body-bounds", "$.invariants.body_bounds_nm",
                   "[left,bottom,right,top] integer bounds required")

    body_assets = {item.get("id") for item in collections["assets"] if isinstance(item, dict)}
    for index, body in enumerate(collections["bodies"]):
        if not isinstance(body, dict):
            continue
        if body.get("asset_id") not in body_assets:
            _issue(issues, "error", "asset-ref", f"$.bodies[{index}].asset_id", str(body.get("asset_id")))
        if not _int_vector(body.get("at_nm"), 3) or not _int_vector(body.get("rotation_udeg"), 3):
            _issue(issues, "error", "body-transform", f"$.bodies[{index}]", "integer 3-axis transform required")
        color = body.get("color_rgba")
        if not (isinstance(color, list) and len(color) == 4 and
                all(isinstance(channel, int) and 0 <= channel <= 255 for channel in color)):
            _issue(issues, "error", "body-color", f"$.bodies[{index}].color_rgba", "four 0..255 integers required")
        for field in ("standoff_height_nm", "overall_height_nm", "opacity_ppm"):
            if field in body and (not isinstance(body[field], int) or isinstance(body[field], bool)):
                _issue(issues, "error", "body-property", f"$.bodies[{index}].{field}", "integer required")
        if "overall_height_nm" in body and isinstance(body["overall_height_nm"], int) and body["overall_height_nm"] < 0:
            _issue(issues, "error", "body-height", f"$.bodies[{index}].overall_height_nm", "non-negative required")
        if "opacity_ppm" in body and isinstance(body["opacity_ppm"], int) and not 0 <= body["opacity_ppm"] <= 1_000_000:
            _issue(issues, "error", "body-opacity", f"$.bodies[{index}].opacity_ppm", "0..1000000 required")
        if "embedded" in body and not isinstance(body["embedded"], bool):
            _issue(issues, "error", "body-property", f"$.bodies[{index}].embedded", "boolean required")
        _validate_altium_extension(body, f"$.bodies[{index}]", issues)

    supplied = document.get("content_hash")
    try:
        calculated = content_hash(document)
    except (TypeError, ValueError) as exc:
        calculated = None
        _issue(issues, "error", "canonical-value", "$", str(exc))
    if calculated is not None and supplied is not None and supplied != calculated:
        _issue(issues, "error", "content-hash", "$.content_hash", f"expected {calculated}")
    errors = [item for item in issues if item.severity == "error"]
    return {"valid": not errors, "schema": SCHEMA, "version": VERSION,
            "content_hash": calculated, "pad_count": len(pads),
            "issues": [asdict(item) for item in issues]}


def semantic_diff(before: dict, after: dict) -> dict:
    left, right = _normalize(before), _normalize(after)
    scalar_changes = []
    for key in sorted((set(left) | set(right)) - SORTED_ID_COLLECTIONS):
        if left.get(key) != right.get(key):
            scalar_changes.append({"field": key, "before": left.get(key), "after": right.get(key)})
    collections = {}
    for key in sorted(SORTED_ID_COLLECTIONS):
        old = {item["id"]: item for item in left.get(key, []) if isinstance(item, dict) and "id" in item}
        new = {item["id"]: item for item in right.get(key, []) if isinstance(item, dict) and "id" in item}
        changed = [{"id": identifier, "before": old[identifier], "after": new[identifier]}
                   for identifier in sorted(old.keys() & new.keys()) if old[identifier] != new[identifier]]
        collections[key] = {"added": sorted(new.keys() - old.keys()),
                            "removed": sorted(old.keys() - new.keys()), "changed": changed}
    changed = bool(scalar_changes or any(value["added"] or value["removed"] or value["changed"]
                                         for value in collections.values()))
    return {"changed": changed, "before_hash": content_hash(before), "after_hash": content_hash(after),
            "fields": scalar_changes, "collections": collections}


def to_transaction(document: dict) -> dict:
    report = validate(document)
    if not report["valid"]:
        raise ValueError("invalid footprint IR: " + "; ".join(
            f"{item['path']}: {item['message']}" for item in report["issues"] if item["severity"] == "error"))
    padstacks = {item["id"]: item for item in document.get("padstacks", [])}
    pads, tracks, arcs, texts, unsupported = [], [], [], [], []
    layer_names = {"copper.top": "TopLayer", "copper.bottom": "BottomLayer",
                   "silkscreen.top": "TopOverlay", "silkscreen.bottom": "BottomOverlay",
                   "assembly.top": "Mechanical1", "courtyard.top": "Mechanical15",
                   "paste.top": "TopPaste", "soldermask.top": "TopSolder"}
    for item in document.get("primitives", []):
        kind = item.get("type")
        if item.get("altium"):
            raise ValueError(f"native transaction writer has no verified generic property setter for {item['id']}")
        unsupported_typed = sorted(set(item) & {"locked", "keepout", "holes_nm", "font", "mirrored",
                                                "bold", "italic", "justification", "inverted",
                                                "start_cap", "end_cap"})
        if unsupported_typed:
            raise ValueError(f"native transaction writer cannot yet prove {item['id']} properties: {unsupported_typed}")
        if kind == "line":
            tracks.append({"x1": item["start_nm"][0], "y1": item["start_nm"][1],
                           "x2": item["end_nm"][0], "y2": item["end_nm"][1],
                           "width": item["width_nm"], "layer": layer_names.get(item["layer"], item["layer"])})
            continue
        if kind == "arc":
            arcs.append({"x_center": item["center_nm"][0], "y_center": item["center_nm"][1],
                         "radius": item["radius_nm"], "width": item["width_nm"],
                         "start_angle": item["start_udeg"] / 1_000_000,
                         "end_angle": (item["start_udeg"] + item["sweep_udeg"]) / 1_000_000,
                         "layer": layer_names.get(item["layer"], item["layer"])})
            continue
        if kind == "text":
            texts.append({"text": item["text"], "x": item["at_nm"][0], "y": item["at_nm"][1],
                          "size": item["height_nm"], "width": item["stroke_nm"],
                          "rotation": item.get("rotation_udeg", 0) / 1_000_000,
                          "layer": layer_names.get(item["layer"], item["layer"])})
            continue
        if kind == "fill":
            unsupported.append(kind); continue
        if kind != "pad":
            unsupported.append(kind); continue
        shape = padstacks[item["padstack_id"]]["copper"]
        if shape["kind"] == "circle":
            x_size = y_size = shape["diameter_nm"]; native_shape = "round"
        else:
            x_size, y_size = shape["size_nm"]
            native_shape = ("rectangular" if shape["kind"] == "rect" else
                            "octagonal" if shape["kind"] == "octagon" else "round")
        drill_spec = padstacks[item["padstack_id"]].get("drill") or {}
        if padstacks[item["padstack_id"]].get("altium"):
            raise ValueError(f"native transaction writer has no verified generic padstack property setter for {item['padstack_id']}")
        drill = drill_spec.get("diameter_nm", 0)
        pads.append({"designator": item["designator"], "x": item["at_nm"][0], "y": item["at_nm"][1],
                     "x_size": x_size, "y_size": y_size, "hole_size": drill,
                     "shape": native_shape,
                     "layer": "MultiLayer" if drill else "TopLayer",
                     "rotation_udeg": item.get("rotation_udeg", 0)})
    if unsupported:
        raise ValueError(f"native transaction conversion does not support primitive types: {sorted(set(unsupported))}")
    if document.get("bodies"):
        raise ValueError("native transaction conversion requires a verified component-body/STEP writer")
    return {"unit": "nm", "footprints": [{"name": document["name"],
            "description": document.get("description", "Imported from footprint IR"),
            "pads": pads, "tracks": tracks, "arcs": arcs, "texts": texts}]}


def to_pad_transaction(document: dict) -> dict:
    """Compatibility canary that intentionally drops non-pad primitives."""
    report = validate(document)
    if not report["valid"]:
        raise ValueError("invalid footprint IR")
    canary = {key: value for key, value in document.items() if key != "content_hash"}
    canary.update({"primitives": [item for item in document.get("primitives", [])
                                  if item.get("type") == "pad"], "bodies": []})
    full = to_transaction(canary)
    full["footprints"][0]["tracks"] = []
    full["footprints"][0]["arcs"] = []
    full["footprints"][0]["texts"] = []
    return full
