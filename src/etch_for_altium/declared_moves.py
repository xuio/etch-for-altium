from __future__ import annotations

"""Independent Python cross-check for uniform identity-preserving moves.

The native/standalone .NET core is the execution data plane.  This module is
intentionally separate code and exists to reproduce plan hashes in CI.
"""

from copy import deepcopy
from typing import Any

from .design_merkle import qualified_hash

VERSION = "2.0.0"
CATALOG_SCHEMA = "org.etch.resource-catalog"
DECLARATION_SCHEMA = "org.etch.declared-move-set"
PLAN_SCHEMA = "org.etch.declared-move-plan"
REQUIRED_CONTINUITY_SURFACES = ["history", "blessing-ledger", "receipt", "cache"]

CAPABILITIES: dict[str, tuple[bool, bool, str, str, str | None]] = {
    "library-symbol": (True, True, "library.state.apply", "native library component identity plus explicit moved declaration", None),
    "library-footprint": (True, True, "library.state.apply", "native library component identity plus explicit moved declaration", None),
    "sheet": (False, False, "none", "native document path is the document identity", "NATIVE_PATH_IDENTITY_IMMOVABLE"),
    "component": (True, False, "design.annotation_swap.apply", "schematic source UniqueID/correlation key; physical designator is mutable", None),
    "net": (True, False, "pcb.eco_from_schematic", "compiled endpoint membership; schematic net label is mutable", None),
    "class": (True, False, "design.pcb.apply", "Etch-owned IPCB_ObjectClass UniqueID", None),
    "room": (True, False, "design.pcb.apply", "Etch-owned IPCB_ConfinementConstraint UniqueID", None),
    "variant": (True, False, "design.variant.apply", "IProjectVariant unique_id; description is semantic name", None),
    "output-medium": (True, False, "design.outjob.apply", "native medium-kind plus ordinal identity; IWSM_OutputMedium name is mutable", None),
    "output-generator": (False, False, "none", "native generator tuple and medium membership form identity; no exact rename setter", "NATIVE_GENERATOR_IDENTITY_IMMOVABLE"),
}


def stamp(value: dict[str, Any]) -> dict[str, Any]:
    result = deepcopy(value); result.pop("content_hash", None)
    result["content_hash"] = qualified_hash(result)
    return result


def _require(document: dict[str, Any], schema: str) -> None:
    if document.get("schema") != schema or document.get("version") != VERSION:
        raise ValueError(f"unsupported {schema}")
    if document.get("content_hash") != qualified_hash(document):
        raise ValueError(f"{schema} content_hash mismatch")


def _index(catalog: dict[str, Any]) -> dict[str, dict[str, Any]]:
    output: dict[str, dict[str, Any]] = {}
    for item in catalog.get("resources", []):
        for field in ("address", "resource_kind", "native_name", "stable_identity", "semantic_payload_hash"):
            if not isinstance(item.get(field), str) or not item[field]: raise ValueError(f"missing {field}")
        if item["address"] in output: raise ValueError(f"duplicate resource address: {item['address']}")
        output[item["address"]] = item
    return output


def _blocker(move_id: str, code: str, source: str, target: str, detail: str | None = None) -> dict[str, Any]:
    return {"id": move_id, "code": code, "from_address": source, "to_address": target, "detail": detail}


def plan(observed_catalog: dict[str, Any], desired_catalog: dict[str, Any], declarations: dict[str, Any]) -> dict[str, Any]:
    _require(observed_catalog, CATALOG_SCHEMA); _require(desired_catalog, CATALOG_SCHEMA); _require(declarations, DECLARATION_SCHEMA)
    provider = observed_catalog["provider_fingerprint"]
    if provider != desired_catalog["provider_fingerprint"] or provider != declarations["provider_fingerprint"]:
        raise ValueError("declared move inputs use different provider fingerprints")
    if declarations["observed_root"] != observed_catalog["content_hash"] or declarations["desired_root"] != desired_catalog["content_hash"]:
        raise ValueError("declared move set is not root-bound")
    observed, desired = _index(observed_catalog), _index(desired_catalog)
    by_from: dict[str, dict[str, Any]] = {}; targets: set[str] = set(); operations: list[dict[str, Any]] = []; blockers: list[dict[str, Any]] = []
    for move in sorted(declarations.get("moves", []), key=lambda item: item["id"]):
        move_id, source, target = move["id"], move["from_address"], move["to_address"]
        if source in by_from or target in targets: blockers.append(_blocker(move_id, "MOVE_MAPPING_AMBIGUOUS", source, target)); continue
        by_from[source] = move; targets.add(target)
        before, after = observed.get(source), desired.get(target)
        if before is None: blockers.append(_blocker(move_id, "MOVE_SOURCE_MISSING", source, target)); continue
        if after is None: blockers.append(_blocker(move_id, "MOVE_TARGET_MISSING", source, target)); continue
        kind = move["resource_kind"]
        if kind != before["resource_kind"] or kind != after["resource_kind"]: blockers.append(_blocker(move_id, "MOVE_KIND_MISMATCH", source, target)); continue
        capability = CAPABILITIES.get(kind)
        if capability is None: blockers.append(_blocker(move_id, "MOVE_KIND_UNKNOWN", source, target)); continue
        stable = move["stable_identity"]
        if stable != before["stable_identity"] or stable != after["stable_identity"]: blockers.append(_blocker(move_id, "MOVE_STABLE_IDENTITY_MISMATCH", source, target)); continue
        if move["from_name"] != before["native_name"] or move["to_name"] != after["native_name"]: blockers.append(_blocker(move_id, "MOVE_NAME_BINDING_MISMATCH", source, target)); continue
        if before["semantic_payload_hash"] != after["semantic_payload_hash"]: blockers.append(_blocker(move_id, "MOVE_CONTAINS_SEMANTIC_DRIFT", source, target)); continue
        supported, address_rekey, route, authority, wall = capability
        if not supported: blockers.append(_blocker(move_id, wall or "MOVE_UNSUPPORTED", source, target, authority)); continue
        if source != target and not address_rekey: blockers.append(_blocker(move_id, "NATIVE_ADDRESS_REKEY_UNSUPPORTED", source, target, "Native identity supports name mutation only; retain the canonical address.")); continue
        if source != target and target in observed: blockers.append(_blocker(move_id, "MOVE_TARGET_COLLISION", source, target)); continue
        if source != target and source in desired: blockers.append(_blocker(move_id, "MOVE_SOURCE_RETAINED", source, target)); continue
        if sorted(move.get("continuity_surfaces", REQUIRED_CONTINUITY_SURFACES)) != sorted(REQUIRED_CONTINUITY_SURFACES):
            blockers.append(_blocker(move_id, "CONTINUITY_SURFACE_SET_INCOMPLETE", source, target,
                                     "Declared moves must preserve history, blessing-ledger, receipt and cache bindings.")); continue
        operations.append({"id": move_id, "action": "move", "resource_kind": kind, "from_address": source, "to_address": target,
                           "from_name": before["native_name"], "to_name": after["native_name"], "stable_identity": stable,
                           "semantic_payload_hash": before["semantic_payload_hash"], "native_route": route, "identity_authority": authority,
                           "continuity_surfaces": deepcopy(REQUIRED_CONTINUITY_SURFACES)})
    before_stable: dict[str, list[dict[str, Any]]] = {}; after_stable: dict[str, list[dict[str, Any]]] = {}
    for value in observed.values(): before_stable.setdefault(value["stable_identity"], []).append(value)
    for value in desired.values(): after_stable.setdefault(value["stable_identity"], []).append(value)
    for stable in sorted(set(before_stable) & set(after_stable)):
        if len(before_stable[stable]) != 1 or len(after_stable[stable]) != 1:
            blockers.append(_blocker("identity:" + stable, "STABLE_IDENTITY_AMBIGUOUS", "", "")); continue
        before, after = before_stable[stable][0], after_stable[stable][0]
        source, target = before["address"], after["address"]
        if source == target and before["native_name"] == after["native_name"]: continue
        declaration = by_from.get(source)
        if declaration is None or declaration["to_address"] != target or target not in targets:
            blockers.append(_blocker("identity:" + stable, "UNDECLARED_IDENTITY_CHANGE", source, target))
    result = {"schema": PLAN_SCHEMA, "version": VERSION, "observed_root": observed_catalog["content_hash"], "desired_root": desired_catalog["content_hash"],
              "declaration_hash": declarations["content_hash"], "provider_fingerprint": provider, "operations": operations, "blockers": blockers,
              "summary": {"move_count": len(operations), "blocker_count": len(blockers), "supported_kind_count": len({row["resource_kind"] for row in operations})}}
    return stamp(result)
