from __future__ import annotations

"""Canonical whole-library desired/observed state and reconciliation.

This is the portable half of the managed Altium provider.  The native plugin
performs the authoritative refresh/apply loop; this module deliberately has no
Altium dependency so bundles, plans and receipts remain reviewable in CI.
"""

from copy import deepcopy
import hashlib
import html
import json
import math
from decimal import Decimal, InvalidOperation
from pathlib import Path
import unicodedata
import re
from typing import Any

from .ir_namespace import canonical_id, matches


BUNDLE_SCHEMA = "org.etch.library-bundle"
LOSS_SCHEMA = "org.etch.library-loss-report"
STATE_SCHEMA = "org.etch.library-state"
PLAN_SCHEMA = "org.etch.library-plan"
RECEIPT_SCHEMA = "org.etch.library-apply-receipt"
ADOPTION_SCHEMA = "org.etch.library-adoption-report"
GENERATOR_SCHEMA = "org.etch.library-generator-source"
LAYER_PROFILE_SCHEMA = "org.etch.library-layer-profile"
VERSION = "1.0.0"
TERMINAL_ACTIONS = {"create", "update", "move", "delete", "state-update", "no-op", "preserve", "blocked", "conflict"}
ELECTRICAL_RISKS = {"pin-number", "pad-designator", "pin-pad-map", "drill", "plating", "layer-role"}
VOLATILE = {
    "content_hash", "generated_utc", "observed_utc", "applied_utc",
    # Provider-local execution hints. The embedded model bytes are identified by
    # model_sha256; moving an otherwise identical bundle must not create drift.
    "model_path", "native_path", "model_asset_sha256", "raw_sha256", "model_checksum",
    # Altium may regenerate runtime UniqueIDs. Primitive identity is the stable
    # content-occurrence ID used for review/matching, not semantic geometry.
    "unique_id",
}
SORTED_COLLECTIONS = {
    "resources": "address",
    "assets": "sha256",
    "blockers": "id",
    "operations": "address",
    "moved": "from",
}
ANGLE_FIELDS = {
    "rotation_deg", "hole_rotation_deg", "start_deg", "end_deg", "start_angle_deg", "end_angle_deg",
    "model_planar_rotation", "model_rotation",
}


def _canonical_angle(value: str) -> str:
    try:
        source = Decimal(value)
    except InvalidOperation:
        return value
    if not source.is_finite():
        return value
    normalized = source % Decimal(360)
    if normalized < 0:
        normalized += Decimal(360)
    if normalized == 0 and source != 0:
        normalized = Decimal(360)
    text = format(normalized, "f") if normalized else "0"
    if "." in text:
        text = text.rstrip("0").rstrip(".")
    return text or "0"


def _normalize(value: Any, key: str | None = None) -> Any:
    if isinstance(value, dict):
        source = dict(value)
        if source.get("kind") == "arc" and "start_deg" in source and "end_deg" in source:
            try:
                start = Decimal(str(source["start_deg"])); end = Decimal(str(source["end_deg"]))
                if start.is_finite() and end.is_finite() and (start - end) % Decimal(360) == 0:
                    # Altium may serialize a full circle as A→A on the source
                    # library and 0→360 after native recreation. They describe
                    # the same closed arc and must not create perpetual drift.
                    source["start_deg"] = "0"; source["end_deg"] = "360"
            except InvalidOperation:
                pass
        # Font IDs are local to one SchLib. Once portable native semantics are
        # present, the integer is only a runtime cache key and must not affect
        # desired/observed identity.
        if isinstance(source.get("font_spec"), dict):
            source.pop("font_id", None)
        # Paste sized by percent: Altium derives the paste expansion from the
        # percent, so the expansion is not part of the primitive's identity.
        if "paste_mask_percent" in source:
            source.pop("paste_mask_expansion_internal", None)
        if source.get("kind") == "track" and all(key in source for key in ("x1_internal", "y1_internal", "x2_internal", "y2_internal")):
            first = (source["x1_internal"], source["y1_internal"])
            second = (source["x2_internal"], source["y2_internal"])
            if first > second:
                source["x1_internal"], source["y1_internal"] = second
                source["x2_internal"], source["y2_internal"] = first
        if source.get("kind") == "designator" and "read_only_state" in source:
            source["read_only_state"] = 1
        if source.get("kind") == "parameter" and source.get("name") == "Comment" and "area_color" in source:
            source["area_color"] = 12632256
        if (source.get("kind") == "parameter" and isinstance(source.get("value"), str)
                and source["value"].lower().startswith(("http://", "https://")) and "color" in source):
            # AD26 styles URL-valued parameters with its native hyperlink text
            # color during registration/save, independent of parameter name.
            source["color"] = 8388608
        if source.get("kind") == "polyline":
            # AD's SchPolyline registration cache always persists IsSolid=true;
            # it is a native invariant rather than a writable style choice.
            source["solid"] = True
        if source.get("kind") in {"parameter", "designator"} and source.get("autoposition") is True:
            # Altium recomputes text placement after the final component
            # parameter set is registered.  The coordinate is derived native
            # layout state when Autoposition is enabled; the mode remains
            # semantic, while hashing the transient coordinate creates an
            # unresolvable refresh/apply loop.
            source.pop("at_internal", None)
        return {str(k): _normalize(v, str(k)) for k, v in sorted(source.items()) if k not in VOLATILE}
    if isinstance(value, list):
        result = [_normalize(item, key) for item in value]
        if key in {"primitives", "approvals", "risks", "required_approvals", "ignore_changes"}:
            result.sort(key=lambda item: json.dumps(item, ensure_ascii=False, sort_keys=True,
                                                    separators=(",", ":")))
            return result
        field = SORTED_COLLECTIONS.get(key or "")
        if field and all(isinstance(item, dict) and field in item for item in result):
            result.sort(key=lambda item: str(item[field]))
        return result
    if isinstance(value, str):
        text = unicodedata.normalize("NFC", value)
        if key in ANGLE_FIELDS:
            return _canonical_angle(text)
        if key == "map_as_string" and re.fullmatch(r"\s*\([^():,]+:[^():,]+\)(\s*,\s*\([^():,]+:[^():,]+\))*\s*", text):
            pairs = [(left.strip(), right.strip()) for left, right in re.findall(r"\(([^():,]+):([^():,]+)\)", text)]
            return ",".join(f"({left}:{right})" for left, right in sorted(pairs))
        return text
    if value is None or isinstance(value, (bool, int)):
        return value
    if isinstance(value, float):
        if not math.isfinite(value):
            raise ValueError("canonical library state forbids non-finite numbers")
        # Native floating-point properties must be encoded as round-trip decimal
        # strings in the Altium envelope. Integral JSON numbers are normalized.
        if value.is_integer():
            return int(value)
        raise ValueError("canonical library state forbids non-integral JSON numbers")
    raise TypeError(f"unsupported canonical library value: {type(value).__name__}")


def canonical_bytes(value: Any) -> bytes:
    # Keep byte-for-byte parity with System.Text.Json's compact native provider
    # encoding.  The human-readable document may end in LF; the hash payload does
    # not include that serialization detail.
    return json.dumps(_normalize(value), ensure_ascii=False, sort_keys=True,
                      separators=(",", ":")).encode("utf-8")


def content_hash(value: Any) -> str:
    """Identity of a canonical document. A library bundle is hashed in its full form, so the short
    form ``etch pull`` writes and the full form the host reads carry the same hash."""
    return "sha256:" + hashlib.sha256(canonical_bytes(expand_form(value))).hexdigest()


#: Font 1 of a new SchLib: Altium's default system font, in the current ``font_spec`` form.
DEFAULT_SCH_FONT_SPEC = {"name": "Times New Roman", "size_internal": 10, "rotation": 0, "underline": False,
                         "italic": False, "bold": False, "strikeout": False}


#: The area colour Altium 26 keeps on every parameter and designator. Text has no fill, and AD26 reopens
#: a saved SchLib with this value whatever was written (0 and 255 were both read back as this colour).
DEFAULT_SCH_TEXT_AREA_COLOR = 12632256

#: Fields of a second designator or Comment that may differ from the first and still be the same text:
#: identity and fields Altium owns or derives (read-only state, area colour, auto-placed position).
_BUILTIN_COPY_FIELDS = frozenset({"unique_id", "read_only_state", "area_color", "at_internal"})


def _builtin_text_key(primitive: dict) -> str | None:
    """'designator' or 'comment' for the two texts Altium keeps once per symbol, else None."""
    if primitive.get("kind") == "designator":
        return "designator"
    if primitive.get("kind") == "parameter" and str(primitive.get("name") or "").lower() == "comment":
        return "comment"
    return None


def migrate_symbol_ir(document: dict) -> list[str]:
    """Upgrade older SchLib symbol IR in place to the current form; return one plain line per change kind.

    Older bundles carry a SchLib-local ``font_id`` instead of the portable ``font_spec``, keep the
    derived ``at_internal`` of auto-positioned text, and write pin maps in source order. The host
    observes ``font_spec`` and sorted pin maps, so such a bundle never converges as written. Font 1 is
    Altium's default font (:data:`DEFAULT_SCH_FONT_SPEC`); other font IDs depend on the source
    library's font table, so they are left as they are (:func:`symbol_ir_refusals` names them).

    Altium keeps one designator and one Comment per symbol and no area colour on text. A second copy
    of either text that matches the first (apart from :data:`_BUILTIN_COPY_FIELDS`) is dropped, and
    text area colours are set to :data:`DEFAULT_SCH_TEXT_AREA_COLOR`; a text without ``value`` gets the
    empty value Altium reads back. Copies that differ are left for
    :func:`symbol_ir_refusals`.
    """
    if str(document.get("library_kind") or "").lower() != "schlib":
        return []
    fonts = dropped_ids = positions = maps = areas = values = 0
    copies: list[str] = []
    for resource in document.get("resources") or []:
        spec = resource.get("spec") if isinstance(resource, dict) else None
        if not isinstance(spec, dict):
            continue
        for implementation in spec.get("implementations") or []:
            if isinstance(implementation, dict) and isinstance(implementation.get("map_as_string"), str):
                ordered = _normalize(implementation["map_as_string"], "map_as_string")
                if ordered != implementation["map_as_string"]:
                    implementation["map_as_string"] = ordered
                    maps += 1
        for primitive in spec.get("primitives") or []:
            if not isinstance(primitive, dict):
                continue
            if "font_id" in primitive and isinstance(primitive.get("font_spec"), dict):
                del primitive["font_id"]
                dropped_ids += 1
            elif "font_id" in primitive and primitive["font_id"] == 1:
                del primitive["font_id"]
                primitive["font_spec"] = dict(DEFAULT_SCH_FONT_SPEC)
                fonts += 1
            if primitive.get("kind") in {"parameter", "designator"} and primitive.get("autoposition") is True \
                    and "at_internal" in primitive:
                del primitive["at_internal"]
                positions += 1
            if primitive.get("kind") in {"parameter", "designator"} and "area_color" in primitive \
                    and primitive["area_color"] != DEFAULT_SCH_TEXT_AREA_COLOR:
                primitive["area_color"] = DEFAULT_SCH_TEXT_AREA_COLOR
                areas += 1
            if primitive.get("kind") in {"parameter", "designator"} and "value" not in primitive:
                primitive["value"] = ""
                values += 1
        # Second pass, on the upgraded texts: drop a later designator/Comment that matches the first copy.
        first: dict[str, dict] = {}
        kept: list = []
        for primitive in spec.get("primitives") or []:
            key = _builtin_text_key(primitive) if isinstance(primitive, dict) else None
            if key is not None and key in first:
                original = first[key]
                if all(primitive.get(field) == original.get(field)
                       for field in (set(primitive) | set(original)) - _BUILTIN_COPY_FIELDS):
                    copies.append(f"{resource.get('name')} {key}")
                    continue
            elif key is not None:
                first[key] = primitive
            kept.append(primitive)
        if isinstance(spec.get("primitives"), list) and len(kept) != len(spec["primitives"]):
            spec["primitives"] = kept
    lines = []
    if fonts:
        lines.append(f"{fonts} text font(s): font_id 1 -> font_spec (Altium's default Times New Roman 10)")
    if dropped_ids:
        lines.append(f"{dropped_ids} redundant font_id(s) removed (font_spec is the font)")
    if positions:
        lines.append(f"{positions} at_internal of auto-positioned text removed (Altium places that text)")
    if maps:
        lines.append(f"{maps} pin map(s) sorted to the canonical (pin:pad) order")
    if areas:
        lines.append(f"{areas} text area colour(s) set to Altium's default {DEFAULT_SCH_TEXT_AREA_COLOR} "
                     "(Altium keeps no other area colour on parameters and designators)")
    if values:
        lines.append(f"{values} text(s) without a value given the empty value (Altium reads them back as \"\")")
    if copies:
        lines.append(f"{len(copies)} repeated designator/Comment text(s) removed (Altium keeps one of each per "
                     "symbol; the first is kept): " + "; ".join(copies[:5]) + (" ..." if len(copies) > 5 else ""))
    return lines


def symbol_ir_refusals(document: dict) -> list[tuple[str, str]]:
    """``(code, message)`` for SchLib symbol IR that cannot converge as written; run after :func:`migrate_symbol_ir`.

    ``SCHLIB_FONT_ID_UNRESOLVED``: a text names a SchLib-local ``font_id`` without ``font_spec``. The
    host reads every font back as ``font_spec``, and the ID means a different font in another library.
    ``SYMBOL_DUPLICATE_BUILTIN_TEXT``: a symbol has two designators or two Comment parameters that
    differ. Altium keeps one of each, so one of them would be lost.
    """
    if str(document.get("library_kind") or "").lower() != "schlib":
        return []
    fonts: list[str] = []
    duplicates: list[str] = []
    for resource in document.get("resources") or []:
        spec = resource.get("spec") if isinstance(resource, dict) else None
        if not isinstance(spec, dict):
            continue
        seen: dict[str, int] = {}
        for primitive in spec.get("primitives") or []:
            if not isinstance(primitive, dict):
                continue
            if "font_id" in primitive and not isinstance(primitive.get("font_spec"), dict):
                fonts.append(f"{resource.get('name')} {primitive.get('kind')} {primitive.get('name') or ''}".strip()
                             + f" (font_id {primitive['font_id']})")
            key = _builtin_text_key(primitive)
            if key is not None:
                seen[key] = seen.get(key, 0) + 1
                if seen[key] == 2:
                    duplicates.append(f"{resource.get('name')} {key}")
    refusals = []
    if fonts:
        refusals.append(("SCHLIB_FONT_ID_UNRESOLVED",
                         f"{len(fonts)} text(s) name a SchLib-local font_id without font_spec, so the library can never "
                         "match them: add font_spec (pull the source library with this etch to get it): "
                         + "; ".join(fonts[:5]) + (" ..." if len(fonts) > 5 else "")))
    if duplicates:
        refusals.append(("SYMBOL_DUPLICATE_BUILTIN_TEXT",
                         f"{len(duplicates)} symbol(s) have two different designator or Comment texts; Altium keeps "
                         "one of each, so keep one: " + "; ".join(duplicates[:5]) + (" ..." if len(duplicates) > 5 else "")))
    return refusals


def semantic_step_hash(payload: bytes | str, *, legacy: bool = False) -> str:
    """Hash stable STEP geometry while retaining raw bytes as a separate asset hash.

    Altium's Open CASCADE exporter changes timestamps, assembly occurrence IDs,
    and sometimes its redundant presentation records when exporting an unchanged
    embedded model. Shape/product topology precedes the presentation section in
    these native exports, so those writer artifacts are excluded from identity.
    """
    # Match .NET File.ReadAllText(path, Encoding.UTF8): legacy STEP headers can
    # contain Windows-1252 bytes, and the provider's UTF-8 decoder replaces
    # malformed sequences rather than rejecting an otherwise valid model.
    text = payload.decode("utf-8", errors="replace") if isinstance(payload, bytes) else payload
    text = text.replace("\r\n", "\n")
    text = re.sub(r"(FILE_NAME\s*\(\s*'[^']*'\s*,\s*)'[^']*'", r"\1'<timestamp>'", text)
    text = re.sub(r"(NEXT_ASSEMBLY_USAGE_OCCURRENCE\s*\(\s*)'[^']*'", r"\1'<occurrence>'", text)
    # v2: the Open CASCADE writer's assembly product name ends in a per-process
    # counter ('Open CASCADE STEP translator 7.9 240'), so unchanged models differed.
    if not legacy:
        text = re.sub(r"'(Open CASCADE STEP translator [0-9.]+) [0-9]+'", r"'\1 <n>'", text)
    presentation = text.find("MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION")
    if presentation >= 0:
        text = text[:presentation]
    canonical: list[str] = []
    quoted = False
    index = 0
    while index < len(text):
        value = text[index]
        if quoted:
            canonical.append(value)
            if value == "'" and index + 1 < len(text) and text[index + 1] == "'":
                index += 1
                canonical.append(text[index])
            elif value == "'":
                quoted = False
        elif value == "'":
            quoted = True
            canonical.append(value)
        elif not value.isspace():
            canonical.append(value)
        index += 1
    return hashlib.sha256("".join(canonical).encode("utf-8")).hexdigest()


def canonical(value: dict) -> dict:
    result = _normalize(deepcopy(value))
    result["content_hash"] = content_hash(result)
    return {key: result[key] for key in sorted(result)}


def load(path: str | Path) -> dict:
    """Read a canonical document. A library bundle in the short form comes back in the full form."""
    return expand_form(json.loads(Path(path).read_text(encoding="utf-8-sig")))


def expand_form(document: Any) -> Any:
    """A library bundle in any accepted form -> the full form the host plans with (other documents unchanged)."""
    from . import library_form
    return library_form.expand(document) if library_form.is_bundle(document) else document


def _text_value(value: Any) -> Any:
    if isinstance(value, dict):
        return {str(key): _text_value(item) for key, item in value.items()}
    if isinstance(value, list):
        return [_text_value(item) for item in value]
    if isinstance(value, float) and math.isfinite(value) and value.is_integer():
        return int(value)              # 1.0 and 1 are one canonical value; write the integer
    return value


def dump_text(value: Any) -> str:
    """The diff-friendly IR text: sorted keys, two-space indent, UTF-8 (no escapes), LF, final newline.

    Every IR file etch writes uses it, so an edit of one field changes one line, and reading
    and rewriting an unchanged document gives the same bytes.
    """
    return json.dumps(_text_value(value), ensure_ascii=False, sort_keys=True, indent=2) + "\n"


def write_text(path: str | Path, value: Any) -> None:
    """Write :func:`dump_text` atomically, with LF line endings on every platform."""
    target = Path(path); target.parent.mkdir(parents=True, exist_ok=True)
    temporary = target.with_name(target.name + ".tmp")
    temporary.write_bytes(dump_text(value).encode("utf-8"))
    temporary.replace(target)


def dump(path: str | Path, value: dict) -> dict:
    result = canonical(value)
    write_text(path, result)
    return result


def dump_transport(path: str | Path, value: dict) -> dict:
    """Write canonical state plus provider-local execution hints.

    The returned identity is computed with the same volatile-field exclusions as
    :func:`dump`, while paths and raw hashes remain in the serialized transport
    envelope for the native provider.
    """
    identity=canonical(value);result=deepcopy(value);result["content_hash"]=identity["content_hash"]
    write_text(path,result)
    return result


def tcoord_to_pm(value: int) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError("Altium TCoord must be an integer")
    return value * 2_540


def pm_to_tcoord(value: int) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError("picometre coordinate must be an integer")
    quotient, remainder = divmod(abs(value), 2_540)
    if remainder:
        raise ValueError(f"{value} pm is not exactly representable on the Altium TCoord grid")
    return -quotient if value < 0 else quotient


def validate_loss_report(report: dict) -> list[dict]:
    errors: list[dict] = []
    if not matches(report.get("schema"), LOSS_SCHEMA) or report.get("version") != VERSION:
        errors.append({"path": "$", "code": "loss-schema"})
    blockers = report.get("blockers")
    if not isinstance(blockers, list):
        errors.append({"path": "$.blockers", "code": "type"}); blockers = []
    for index, blocker in enumerate(blockers):
        if not isinstance(blocker, dict) or not all(isinstance(blocker.get(k), str) and blocker[k]
                                                    for k in ("id", "code", "resource", "message")):
            errors.append({"path": f"$.blockers[{index}]", "code": "blocker"})
    if report.get("complete") is not (len(blockers) == 0):
        errors.append({"path": "$.complete", "code": "completeness-mismatch"})
    return errors


def validate_layer_profile(profile: dict, *, require_assembly: bool = False) -> list[dict]:
    """Validate explicit, fail-closed mapping from semantic roles to native layers."""
    errors: list[dict] = []
    if not matches(profile.get("schema"), LAYER_PROFILE_SCHEMA) or profile.get("version") != VERSION:
        errors.append({"path": "$.layer_profile", "code": "layer-profile-schema"})
    if not isinstance(profile.get("id"), str) or not profile["id"]:
        errors.append({"path": "$.layer_profile.id", "code": "id"})
    roles = profile.get("roles")
    if not isinstance(roles, dict):
        errors.append({"path": "$.layer_profile.roles", "code": "type"}); roles = {}
    elif any(not isinstance(role, str) or not role or not isinstance(layer, str) or not layer
             for role, layer in roles.items()):
        errors.append({"path": "$.layer_profile.roles", "code": "mapping"})
    if require_assembly and not roles.get("assembly.top"):
        errors.append({"path": "$.layer_profile.roles.assembly.top", "code": "required"})
    ambiguities = profile.get("ambiguities", [])
    if not isinstance(ambiguities, list):
        errors.append({"path": "$.layer_profile.ambiguities", "code": "type"}); ambiguities = []
    seen: set[str] = set()
    for index, ambiguity in enumerate(ambiguities):
        path = f"$.layer_profile.ambiguities[{index}]"
        if not isinstance(ambiguity, dict): errors.append({"path": path, "code": "type"}); continue
        role, selected, candidates = ambiguity.get("role"), ambiguity.get("selected"), ambiguity.get("candidates")
        if not isinstance(role, str) or role in seen: errors.append({"path": path+".role", "code": "unique-role"})
        else: seen.add(role)
        if not isinstance(candidates, list) or len({str(value).casefold() for value in candidates}) < 2:
            errors.append({"path": path+".candidates", "code": "ambiguous-candidates"})
        elif not isinstance(selected, str) or selected.casefold() not in {str(value).casefold() for value in candidates}:
            errors.append({"path": path+".selected", "code": "selection"})
        if isinstance(role, str) and roles.get(role) != selected:
            errors.append({"path": path+".selected", "code": "role-selection-mismatch"})
        if not isinstance(ambiguity.get("rationale"), str) or not ambiguity["rationale"].strip():
            errors.append({"path": path+".rationale", "code": "required"})
    return errors


def validate_bundle(bundle: dict, *, require_complete: bool = False) -> dict:
    errors: list[dict] = []
    if not matches(bundle.get("schema"), BUNDLE_SCHEMA) or bundle.get("version") != VERSION:
        errors.append({"path": "$", "code": "bundle-schema"})
    if bundle.get("library_kind") not in {"PcbLib", "SchLib"}:
        errors.append({"path": "$.library_kind", "code": "library-kind"})
    coordinate = bundle.get("coordinate_system")
    if not isinstance(coordinate, dict) or coordinate.get("linear_unit") != "pm":
        errors.append({"path": "$.coordinate_system", "code": "exact-coordinate-contract"})
    resources = bundle.get("resources")
    if not isinstance(resources, list):
        errors.append({"path": "$.resources", "code": "type"}); resources = []
    addresses: set[str] = set()
    names: set[str] = set()
    expected_kind = "footprint" if bundle.get("library_kind") == "PcbLib" else "symbol"
    for index, resource in enumerate(resources):
        path = f"$.resources[{index}]"
        if not isinstance(resource, dict): errors.append({"path": path, "code": "type"}); continue
        address, name = resource.get("address"), resource.get("name")
        if not isinstance(address, str) or not address: errors.append({"path": path+".address", "code": "address"})
        elif address in addresses: errors.append({"path": path+".address", "code": "duplicate"})
        else: addresses.add(address)
        if not isinstance(name, str) or not name: errors.append({"path": path+".name", "code": "name"})
        elif name.casefold() in names: errors.append({"path": path+".name", "code": "duplicate-native-name"})
        else: names.add(name.casefold())
        if resource.get("kind") != expected_kind: errors.append({"path": path+".kind", "code": "resource-kind"})
        if resource.get("ownership", "managed") not in {"managed", "observe", "imported"}:
            errors.append({"path": path+".ownership", "code": "ownership"})
        lifecycle = resource.get("lifecycle", {})
        if not isinstance(lifecycle, dict) or set(lifecycle) - {"prevent_destroy", "ignore_changes"}:
            errors.append({"path": path+".lifecycle", "code": "lifecycle"})
        else:
            if "prevent_destroy" in lifecycle and not isinstance(lifecycle["prevent_destroy"], bool):
                errors.append({"path": path+".lifecycle.prevent_destroy", "code": "type"})
            ignored = lifecycle.get("ignore_changes", [])
            if (not isinstance(ignored, list) or any(not isinstance(item, str) or not item.startswith("/") for item in ignored)
                    or len(set(ignored)) != len(ignored)):
                errors.append({"path": path+".lifecycle.ignore_changes", "code": "json-pointer-list"})
        if not isinstance(resource.get("spec"), dict): errors.append({"path": path+".spec", "code": "spec"})
    moved = bundle.get("moved", [])
    if not isinstance(moved, list):
        errors.append({"path": "$.moved", "code": "type"}); moved = []
    move_from: set[str] = set(); move_to: set[str] = set()
    for index, item in enumerate(moved):
        path = f"$.moved[{index}]"
        if not isinstance(item, dict) or set(item) != {"from", "to"}:
            errors.append({"path": path, "code": "move"}); continue
        source, target = item.get("from"), item.get("to")
        if not isinstance(source, str) or not source or not isinstance(target, str) or not target or source == target:
            errors.append({"path": path, "code": "move-address"}); continue
        if source in move_from or target in move_to:
            errors.append({"path": path, "code": "ambiguous-move"})
        move_from.add(source); move_to.add(target)
    loss = bundle.get("loss_report")
    if not isinstance(loss, dict): errors.append({"path": "$.loss_report", "code": "missing"})
    else:
        errors.extend(validate_loss_report(loss))
        if require_complete and not loss.get("complete", False): errors.append({"path": "$.loss_report", "code": "incomplete"})
    profile = bundle.get("layer_profile")
    if not isinstance(profile, dict): errors.append({"path": "$.layer_profile", "code": "missing"})
    else: errors.extend(validate_layer_profile(profile, require_assembly=bundle.get("library_kind") == "PcbLib"))
    supplied = bundle.get("content_hash"); calculated = content_hash(bundle)
    if supplied is not None and supplied != calculated: errors.append({"path": "$.content_hash", "code": "stale-hash", "expected": calculated})
    return {"valid": not errors, "errors": errors, "content_hash": calculated,
            "resource_count": len(resources), "managed": not errors and bool(loss and loss.get("complete"))}


def _validate_canonical_document(document: dict, schema: str, required: tuple[str, ...]) -> dict:
    errors=[]
    if not matches(document.get("schema"), schema) or document.get("version")!=VERSION:
        errors.append({"path":"$","code":"schema"})
    for field in required:
        if field not in document:errors.append({"path":f"$.{field}","code":"missing"})
    supplied=document.get("content_hash");calculated=content_hash(document)
    if supplied is not None and supplied!=calculated:
        errors.append({"path":"$.content_hash","code":"stale-hash","expected":calculated})
    return {"valid":not errors,"errors":errors,"content_hash":calculated}


def validate(document: dict, root=None) -> dict:
    """CLI-compatible validation for every library state-cycle document."""
    schema=canonical_id(document.get("schema"))
    if schema==LAYER_PROFILE_SCHEMA:
        errors=validate_layer_profile(document)
        return {"valid":not errors,"errors":errors,"content_hash":content_hash(document)}
    if schema==BUNDLE_SCHEMA:return validate_bundle(document)
    if schema==STATE_SCHEMA:return _validate_canonical_document(document,STATE_SCHEMA,("lineage","serial","library_kind","resources"))
    if schema==ADOPTION_SCHEMA:return _validate_canonical_document(document,ADOPTION_SCHEMA,("status","path","native_sha256_before","native_sha256_after","native_mutations","complete","loss_report","observed_hash","resource_count","asset_count","asset_directory","default_ownership","ownership_overrides"))
    if schema==PLAN_SCHEMA:
        result=_validate_canonical_document(document,PLAN_SCHEMA,("library_kind","desired_hash","observed_hash","operations","blockers","summary"))
        operations=document.get("operations",[])
        if (not isinstance(operations,list) or any(not isinstance(item,dict) or item.get("action") not in TERMINAL_ACTIONS
                or not isinstance(item.get("property_changes"),list) for item in operations)):
            result["errors"].append({"path":"$.operations","code":"operations"});result["valid"]=False
        return result
    if schema==GENERATOR_SCHEMA:return _validate_canonical_document(document,GENERATOR_SCHEMA,("generator","inputs","capability_fingerprint","baseline_bundle_hash","cache_key","deltas"))
    if schema==RECEIPT_SCHEMA:return _validate_canonical_document(document,RECEIPT_SCHEMA,("status","path","desired_hash","observed_hash_before","observed_hash_after","native_sha256_before","native_sha256_after","plan_hash","state_hash","state_lineage","state_serial","native_result"))
    return {"valid":False,"errors":[{"path":"$.schema","code":"unsupported-schema"}],"content_hash":content_hash(document)}


canonical_document = canonical


def semantic_diff(before: dict, after: dict) -> dict:
    left, right = _normalize(before), _normalize(after)
    changes: list[dict] = []
    def walk(a: Any, b: Any, path: str) -> None:
        if a == b: return
        if isinstance(a, dict) and isinstance(b, dict):
            for key in sorted(set(a) | set(b)): walk(a.get(key), b.get(key), f"{path}.{key}")
        elif isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
            for index, (left_item, right_item) in enumerate(zip(a, b, strict=True)):
                walk(left_item, right_item, f"{path}[{index}]")
        else: changes.append({"path": path, "before": a, "after": b})
    walk(left, right, "$")
    return {"changed": bool(changes), "before_hash": content_hash(before),
            "after_hash": content_hash(after), "changes": changes}


def property_changes(before: Any, after: Any, path: str = "$") -> list[dict]:
    """Return deterministic leaf-level review changes over canonical values.

    Lists are compared positionally after canonical normalization.  Provider
    bundles already canonicalize unordered primitive collections, so this keeps
    the review payload independent of native iterator order without embedding a
    second reconciliation algorithm in the host.
    """
    left, right = _normalize(before), _normalize(after)
    changes: list[dict] = []

    def walk(a: Any, b: Any, current: str) -> None:
        if a == b:
            return
        if isinstance(a, dict) and isinstance(b, dict):
            for key in sorted(set(a) | set(b)):
                escaped = key.replace("~", "~0").replace("/", "~1")
                walk(a.get(key), b.get(key), f"{current}/{escaped}")
            return
        if isinstance(a, list) and isinstance(b, list) and len(a) == len(b):
            for index, (old, new) in enumerate(zip(a, b, strict=True)):
                walk(old, new, f"{current}/{index}")
            return
        changes.append({"path": current, "before": deepcopy(a), "after": deepcopy(b)})

    walk(left, right, path)
    return changes


def plan_review_html(plan_document: dict, review_artifact: dict | None = None) -> str:
    """Build a self-contained, filterable human review for one immutable plan."""
    validation=validate(plan_document)
    if not validation["valid"]:
        raise ValueError(f"invalid library plan: {validation['errors']}")
    def encoded(value: Any) -> str:
        return html.escape(json.dumps(value, ensure_ascii=False, sort_keys=True), quote=True)
    cards=[]
    for operation in plan_document["operations"]:
        changes="".join(
            f"<tr><td><code>{html.escape(item['path'])}</code></td><td><pre>{encoded(item['before'])}</pre></td><td><pre>{encoded(item['after'])}</pre></td></tr>"
            for item in operation["property_changes"])
        risks=" ".join(f"<span class='risk'>{html.escape(risk)}</span>" for risk in operation["risks"])
        cards.append(
            f"<section class='operation' data-action='{html.escape(operation['action'])}'><h2>{html.escape(operation['name'])}</h2>"
            f"<p><code>{html.escape(operation['address'])}</code> <span class='action'>{html.escape(operation['action'])}</span> {risks}</p>"
            f"<p>{html.escape(operation['reason'])}</p><details {'open' if operation['property_changes'] else ''}><summary>"
            f"{len(operation['property_changes'])} property changes</summary><table><thead><tr><th>Path</th><th>Before</th><th>After</th></tr></thead>"
            f"<tbody>{changes}</tbody></table></details></section>")
    summary=plan_document["summary"]
    review_note=(f"<p>Native review artifact: <code>{html.escape(str(review_artifact.get('content_hash','unhashed')))}</code>; "
                 f"rendered {len(review_artifact.get('render_targets',[]))} affected resources.</p>" if review_artifact else "")
    return f"""<!doctype html><html><head><meta charset='utf-8'><title>Library plan review</title><style>
body{{font:14px system-ui;margin:2rem;background:#f6f7f9;color:#18202a}}header,.operation{{background:white;border:1px solid #d9dee7;border-radius:8px;padding:1rem;margin:.75rem 0}}h1,h2{{margin:.1rem 0 .6rem}}button{{margin:.2rem;padding:.35rem .7rem}}.action,.risk{{display:inline-block;border-radius:1rem;padding:.15rem .5rem;background:#e6edf7}}.risk{{background:#ffe3b5}}table{{border-collapse:collapse;width:100%;table-layout:fixed}}th,td{{border-top:1px solid #ddd;text-align:left;vertical-align:top;padding:.4rem}}th:first-child{{width:25%}}pre{{white-space:pre-wrap;word-break:break-word;margin:0;font-size:12px}}code{{word-break:break-all}}</style></head><body>
<header><h1>{html.escape(plan_document['library_kind'])} plan review</h1><p>Plan <code>{html.escape(plan_document['content_hash'])}</code></p>
<p>{summary['change_count']} changes · {summary['property_change_count']} property deltas · {summary['electrical_risk_count']} electrical risks · {summary['blocker_count']} blockers</p>{review_note}
<div><button onclick="filter('all')">All</button><button onclick="filter('changed')">Changed</button><button onclick="filter('blocked')">Blocked</button><button onclick="filter('risk')">Electrical risk</button></div></header>
{''.join(cards)}<script>function filter(mode){{document.querySelectorAll('.operation').forEach(e=>{{let a=e.dataset.action;let show=mode==='all'||(mode==='changed'&&!['no-op','preserve'].includes(a))||(mode==='blocked'&&['blocked','conflict'].includes(a))||(mode==='risk'&&e.querySelector('.risk'));e.hidden=!show}})}}</script></body></html>"""


def _pointer_parts(pointer: str) -> list[str]:
    if not pointer.startswith("/"):
        raise ValueError(f"ignore_changes path must be a JSON Pointer: {pointer}")
    parts=[]
    for raw in pointer[1:].split("/"):
        if re.search(r"~(?![01])", raw): raise ValueError(f"invalid JSON Pointer escape: {pointer}")
        parts.append(raw.replace("~1", "/").replace("~0", "~"))
    return parts


def _pointer_get(root: Any, parts: list[str]) -> tuple[bool, Any]:
    value=root
    for part in parts:
        if isinstance(value, dict) and part in value: value=value[part]
        elif isinstance(value, list) and part.isdigit() and int(part)<len(value): value=value[int(part)]
        else: return False, None
    return True, value


def _pointer_replace(target: Any, source: Any, pointer: str) -> None:
    parts=_pointer_parts(pointer)
    if not parts: raise ValueError("ignore_changes cannot target the spec root")
    source_exists, source_value=_pointer_get(source, parts)
    parent_exists, parent=_pointer_get(target, parts[:-1])
    if not parent_exists: raise ValueError(f"ignore_changes target parent is absent: {pointer}")
    leaf=parts[-1]
    if isinstance(parent, dict):
        if source_exists: parent[leaf]=deepcopy(source_value)
        else: parent.pop(leaf, None)
    elif isinstance(parent, list) and leaf.isdigit() and int(leaf)<len(parent):
        if source_exists: parent[int(leaf)]=deepcopy(source_value)
        else: parent.pop(int(leaf))
    else: raise ValueError(f"ignore_changes target is not addressable: {pointer}")


def _effective_spec(resource: dict, observed: dict | None) -> dict:
    spec=deepcopy(resource["spec"])
    if observed is None:return spec
    for pointer in resource.get("lifecycle", {}).get("ignore_changes", []):
        _pointer_replace(spec, observed["spec"], pointer)
    return spec


def _risk_signature(spec: dict | None, kind: str, risk: str) -> str:
    spec=spec or {}; primitives=spec.get("primitives", [])
    if risk=="pin-number": value=sorted(str(item.get("designator", "")) for item in primitives if item.get("kind")=="pin")
    elif risk=="pad-designator":
        # The pad-name *set* is unchanged by a permutation such as 1<->2,
        # even though the net-to-physical-land binding has changed.  Include
        # the pad centre so such edits require the electrical-risk approval.
        value=sorted(([str(item.get("designator", "")), item.get("x_internal"), item.get("y_internal")]
                      for item in primitives if item.get("kind")=="pad"),
                     key=lambda item: json.dumps(item, ensure_ascii=False, separators=(",", ":")))
    elif risk=="pin-pad-map": value=sorted(str(item.get("map_as_string", "")) for item in spec.get("implementations", []))
    elif risk in {"drill", "plating"}:
        drilled=[item for item in primitives if item.get("kind")=="pad" and (int(item.get("hole_size_internal",0))>0 or int(item.get("hole_width_internal",0))>0)]
        fields=("hole_size_internal","hole_width_internal","hole_type","drill_type","hole_rotation_deg") if risk=="drill" else ("plated",)
        value=sorted(([item.get(field) for field in fields] for item in drilled),
                     key=lambda item: json.dumps(item, ensure_ascii=False, sort_keys=True, default=str))
    else:value=[]
    return content_hash(value)


def _resource_risks(kind: str, before: dict | None, after: dict | None) -> list[str]:
    candidates=("pin-number","pin-pad-map") if kind=="symbol" else ("pad-designator","drill","plating")
    return [risk for risk in candidates if _risk_signature(before,kind,risk)!=_risk_signature(after,kind,risk)]


def _approval_rows(approvals: list[dict] | None) -> list[dict]:
    rows=deepcopy(approvals or [])
    for row in rows:
        if (not isinstance(row,dict) or set(row)!={"address","risk","before_hash","after_hash"}
                or not isinstance(row["address"],str) or row["risk"] not in ELECTRICAL_RISKS
                or (row["before_hash"] is not None and not re.fullmatch(r"sha256:[0-9a-f]{64}",row["before_hash"]))
                or (row["after_hash"] is not None and not re.fullmatch(r"sha256:[0-9a-f]{64}",row["after_hash"]))):
            raise ValueError(f"invalid lifecycle approval: {row}")
    if len({(r["address"],r["risk"],r["before_hash"],r["after_hash"]) for r in rows})!=len(rows):
        raise ValueError("duplicate lifecycle approval")
    return rows


#: Whitespace Altium trims from a component description on save; plan blocks a desired description that starts or
#: ends with one (LibraryStateActions.cs uses the same set and reason).
DESCRIPTION_TRIM = " \t\r\n"
DESCRIPTION_WHITESPACE_REASON = ("description starts or ends with whitespace, which Altium trims on save; "
                                 "remove it from the desired bundle")


def plan(desired: dict, observed: dict, prior_state: dict | None = None, *, allow_delete: bool = False,
         approvals: list[dict] | None = None) -> dict:
    for label, bundle in (("desired", desired), ("observed", observed)):
        result = validate_bundle(bundle, require_complete=True)
        if not result["valid"]: raise ValueError(f"invalid {label} library bundle: {result['errors']}")
    if desired["library_kind"] != observed["library_kind"]:
        raise ValueError("desired and observed library kinds differ")
    wanted = {item["address"]: item for item in desired["resources"]}
    actual = {item["address"]: item for item in observed["resources"]}
    prior = {item["address"]: item for item in (prior_state or {}).get("resources", [])}
    operations: list[dict] = []
    approvals = _approval_rows(approvals)
    approval_keys={(r["address"],r["risk"],r["before_hash"],r["after_hash"]) for r in approvals}
    prior_profile=(prior_state or {}).get("layer_profile")
    if prior_profile is not None and content_hash(prior_profile)!=content_hash(desired["layer_profile"]):
        before_hash,after_hash=content_hash(prior_profile),content_hash(desired["layer_profile"])
        required={"address":"library.layer_profile","risk":"layer-role","before_hash":before_hash,"after_hash":after_hash}
        approved=(required["address"],required["risk"],before_hash,after_hash) in approval_keys
        operations.append({"address":"library.layer_profile","name":desired["layer_profile"].get("id","layer-profile"),
                           "action":"state-update" if approved else "blocked",
                           "reason":"approved layer-role state change" if approved else "electrical-risk approval required: layer-role",
                           "before_hash":before_hash,"after_hash":after_hash,"risks":["layer-role"],
                           "required_approvals":[] if approved else [required],
                           "property_changes":property_changes(prior_profile, desired["layer_profile"])})
    moved_from: set[str] = set(); moved_to: set[str] = set()
    declared_from: set[str] = set(); declared_to: set[str] = set()
    for move in desired.get("moved", []):
        source, target = move["from"], move["to"]
        reason = None
        if source in declared_from or target in declared_to: reason = "ambiguous moved mapping"
        elif target not in wanted: reason = "moved target missing from desired state"
        elif wanted[target].get("ownership", "managed") != "managed": reason = "moved target is not managed"
        elif source in wanted or (source in actual and target in actual): reason = "moved source/target address collision"
        elif source not in actual and target not in actual: reason = "moved source missing from native library"
        elif source in actual and actual[source]["kind"] != wanted[target]["kind"]: reason = "moved resource kind mismatch"
        declared_from.add(source); declared_to.add(target)
        source_resource=actual.get(source);target_resource=wanted.get(target)
        before_hash=content_hash(source_resource["spec"]) if source_resource else None
        effective_target=_effective_spec(target_resource,source_resource) if target_resource else None
        after_hash=content_hash(effective_target) if effective_target is not None else None
        risks=(_resource_risks(target_resource["kind"],source_resource.get("spec") if source_resource else None,
                               target_resource.get("spec")) if target_resource else [])
        missing=[{"address":target,"risk":risk,"before_hash":before_hash,"after_hash":after_hash}
                 for risk in risks if (target,risk,before_hash,after_hash) not in approval_keys]
        if not reason and missing: reason="electrical-risk approval required: "+", ".join(item["risk"] for item in missing)
        if reason:
            operations.append({"address": target, "from_address": source,
                               "name": wanted.get(target, actual.get(source, {"name": target}))["name"],
                               "action": "blocked", "reason": reason,
                               "before_hash": before_hash, "after_hash": after_hash,
                               "risks": risks, "required_approvals": missing,
                               "property_changes":property_changes(source_resource.get("spec") if source_resource else None,
                                                                    effective_target)})
            continue
        if source not in actual:
            # The declaration remains in desired state after convergence.  Hide
            # the historical source carried by prior state and let the target
            # participate in the ordinary no-op/update comparison.
            moved_from.add(source)
            continue
        moved_from.add(source); moved_to.add(target)
        operations.append({"address": target, "from_address": source,
                           "from_name": actual[source]["name"], "name": wanted[target]["name"],
                           "action": "move", "reason": "explicit moved declaration",
                           "before_hash": before_hash, "after_hash": after_hash,
                           "risks": risks, "required_approvals": [],
                           "property_changes":property_changes(source_resource["spec"], effective_target)})
    for address in sorted((set(wanted) | set(actual) | set(prior)) - moved_from - moved_to):
        want, have, old = wanted.get(address), actual.get(address), prior.get(address)
        action, reason = "no-op", "converged"
        ownership = (want or old or {}).get("ownership", "managed")
        effective = _effective_spec(want, have) if want is not None else None
        before_hash = content_hash(have["spec"]) if have else None
        after_hash = content_hash(effective) if effective is not None else None
        risk_before=(old or have or {}).get("spec")
        risks=_resource_risks((want or old or have)["kind"],risk_before,want.get("spec") if want else None) if want else []
        missing=[{"address":address,"risk":risk,"before_hash":before_hash,"after_hash":after_hash}
                 for risk in risks if (address,risk,before_hash,after_hash) not in approval_keys]
        if want is not None and have is None:
            action, reason = (("create", "missing from native library") if ownership == "managed"
                              else ("blocked", f"ownership mode {ownership} requires an existing native resource"))
        elif want is None and have is not None:
            if old is None or old.get("ownership", "imported") != "managed": action, reason = "preserve", "unmanaged native resource"
            elif old.get("lifecycle", {}).get("prevent_destroy", True): action, reason = "blocked", "prevent_destroy"
            elif allow_delete: action, reason = "delete", "removed from desired state"
            else: action, reason = "blocked", "deletion requires allow_delete"
        elif want is not None and have is not None and after_hash != before_hash:
            if ownership in {"imported", "observe"}:
                action, reason = "preserve", f"ownership mode {ownership}"
            else:
                drifted = old is not None and content_hash(old.get("spec")) != content_hash(have.get("spec"))
                desired_changed = old is None or content_hash(old.get("spec")) != content_hash(want.get("spec"))
                action, reason = ("conflict", "desired and native state both changed") if drifted and desired_changed else ("update", "semantic state differs")
        elif risks and not missing:
            action,reason="state-update","approved lifecycle-only electrical change"
        description = ((want or {}).get("spec") or {}).get("description")
        if (action in {"create", "update"} and isinstance(description, str) and description != description.strip(DESCRIPTION_TRIM)
                and description != ((have or {}).get("spec") or {}).get("description")):
            # Altium trims these on save, so the apply would read back a different description and roll back.
            action, reason = "blocked", DESCRIPTION_WHITESPACE_REASON
        if missing and ownership=="managed": action,reason="blocked","electrical-risk approval required: "+", ".join(item["risk"] for item in missing)
        operations.append({"address": address, "name": (want or have or old)["name"], "action": action,
                           "reason": reason, "before_hash": before_hash, "after_hash": after_hash,
                           "risks":risks,"required_approvals":missing,
                           "property_changes":property_changes(have.get("spec") if have else None, effective)})
    changed_actions={"create","update","move","delete","state-update"}
    before_targets=sorted({op.get("from_name",op["name"]) for op in operations
                           if op["action"] in {"update","move","delete","blocked","conflict"}
                           and op["address"]!="library.layer_profile"})
    after_targets=sorted({op["name"] for op in operations
                          if op["action"] in {"create","update","move"}})
    result = {"schema": PLAN_SCHEMA, "version": VERSION, "library_kind": desired["library_kind"],
              "source_snapshot": deepcopy(desired.get("source_snapshot")),
              "desired_hash": content_hash(desired), "observed_hash": content_hash(observed),
              "prior_state_hash": content_hash(prior_state) if prior_state else None,
              "policy_hash": content_hash({"schema":"org.etch.library-lifecycle-policy","version":"1.0.0",
                  "prevent_destroy_default":True,"unknown_state":"block",
                  "electrical_risks":["drill","layer-role","pad-designator","pin-number","pin-pad-map","plating"]}),
              "provider_fingerprint": content_hash({"schema":"org.etch.library-state-provider-profile","version":"1.0.0",
                  "observation_codec":"library-observation-v1-step-semantic-v1-angle-v1-schsave-v1-stable-id-v1",
                  "plan_schema":"org.etch.library-plan@1.0.0",
                  "authority":"native Altium library object model plus shared managed state engine"}),
              "allow_delete": allow_delete, "approvals": approvals, "operations": operations,
              "blockers": [op for op in operations if op["action"] in {"blocked", "conflict"}],
              "summary":{"operation_count":len(operations),
                         "change_count":sum(op["action"] in changed_actions for op in operations),
                         "blocker_count":sum(op["action"] in {"blocked","conflict"} for op in operations),
                         "electrical_risk_count":sum(len(op["risks"]) for op in operations),
                         "property_change_count":sum(len(op["property_changes"]) for op in operations),
                         "render_targets":{"before":before_targets,"after":after_targets}}}
    return canonical(result)


def move_state_address(state: dict, source: str, target: str) -> dict:
    """Apply an explicit Terraform-style state move without touching Altium."""
    if not source or not target or source == target:
        raise ValueError("state move requires distinct nonempty addresses")
    resources = {item["address"]: item for item in state.get("resources", [])}
    if source not in resources:
        raise KeyError(source)
    if target in resources:
        raise ValueError(f"state move target already exists: {target}")
    result = deepcopy(state);result["previous_state_hash"]=content_hash(state);result["serial"]=int(state.get("serial",0))+1
    item = next(value for value in result["resources"] if value["address"] == source)
    item["address"] = target
    return canonical(result)


def state_from_observed(observed: dict, *, lineage: str, serial: int = 0, ownership: str = "managed",
                        ownership_overrides: dict[str, str] | None = None) -> dict:
    validation = validate_bundle(observed, require_complete=True)
    if not validation["valid"]: raise ValueError(f"cannot adopt incomplete library: {validation['errors']}")
    if ownership not in {"managed", "imported", "observe"}:
        raise ValueError(f"unsupported ownership mode: {ownership}")
    overrides = ownership_overrides or {}
    addresses = {item["address"] for item in observed["resources"]}
    unknown = sorted(set(overrides) - addresses)
    if unknown: raise ValueError(f"ownership override addresses not observed: {unknown}")
    if any(mode not in {"managed", "imported", "observe"} for mode in overrides.values()):
        raise ValueError("ownership override contains an unsupported mode")
    if serial < 0: raise ValueError("state serial must be nonnegative")
    return canonical({"schema": STATE_SCHEMA, "version": VERSION, "lineage": lineage, "serial": serial,
                      "library_kind": observed["library_kind"], "source_observation_hash": content_hash(observed),
                      "source_snapshot": deepcopy(observed.get("source_snapshot")),
                      "layer_profile": deepcopy(observed.get("layer_profile")),
                      "resources": [{**deepcopy(item), "ownership": overrides.get(item["address"], ownership)}
                                    for item in observed["resources"]]})


def adopt_observed(observed: dict, *, lineage: str, path: str, native_sha256: str,
                   asset_directory: str, ownership: str = "imported",
                   ownership_overrides: dict[str, str] | None = None) -> tuple[dict, dict, dict]:
    """Create desired/state/adoption documents without mutating native state."""
    state = state_from_observed(observed, lineage=lineage, ownership=ownership,
                                ownership_overrides=ownership_overrides)
    desired = deepcopy(observed)
    desired.pop("content_hash", None)
    desired["resources"] = deepcopy(state["resources"])
    desired = canonical(desired)
    counts = {mode: sum(item["ownership"] == mode for item in desired["resources"])
              for mode in ("managed", "imported", "observe")}
    if not re.fullmatch(r"[0-9a-f]{64}", native_sha256):
        raise ValueError("native_sha256 must be a lowercase SHA-256")
    report = canonical({"schema": ADOPTION_SCHEMA, "version": VERSION, "status": "adopted",
                        "path": path, "native_sha256_before": native_sha256,
                        "native_sha256_after": native_sha256, "native_mutations": 0,
                        "complete": True, "loss_report": deepcopy(observed["loss_report"]),
                        "resource_count": len(desired["resources"]),
                        "asset_count": len(desired.get("assets", [])), "asset_directory": asset_directory,
                        "default_ownership": ownership,
                        "ownership_overrides": deepcopy(ownership_overrides or {}),
                        "ownership_counts": counts,
                        "observed_hash": content_hash(observed), "desired_hash": content_hash(desired),
                        "state_hash": content_hash(state),
                        "authority": "host adoption transform over caller-hash-verified native observation"})
    return desired, state, report


def generator_source(*, generator: str, inputs: dict, capability_fingerprint: str,
                     baseline_bundle_hash: str, deltas: list[dict] | None = None) -> dict:
    value = {"schema": GENERATOR_SCHEMA, "version": VERSION, "generator": generator,
             "inputs": deepcopy(inputs), "capability_fingerprint": capability_fingerprint,
             "baseline_bundle_hash": baseline_bundle_hash, "deltas": deepcopy(deltas or [])}
    value["cache_key"] = content_hash({"generator": generator, "inputs": inputs,
                                        "capability_fingerprint": capability_fingerprint})
    return canonical(value)
