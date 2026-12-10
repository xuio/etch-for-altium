from __future__ import annotations

"""Deterministic, fail-closed desired-state reconciliation for ECAD resources.

The planner is deliberately independent of Altium.  Native adapters supply an
observed resource graph; this module performs a three-way comparison against
the last applied state and emits immutable, hash-bound operations.
"""

from copy import deepcopy
from datetime import datetime, timezone
import hashlib
import json
import re
from typing import Any, Callable

from .ir_namespace import matches


DESIRED_SCHEMA = "org.etch.desired-state"
STATE_SCHEMA = "org.etch.reconciliation-state"
PLAN_SCHEMA = "org.etch.reconciliation-plan"
RECEIPT_SCHEMA = "org.etch.apply-receipt"
VERSION = "1.0.0"
KINDS = {"pcblib", "schlib", "schdoc", "pcbdoc", "mbsdoc"}
ADDRESS_RE = re.compile(r"^[a-z][a-z0-9_-]*(?:\.[a-z0-9][a-z0-9_.-]*)+$")


def _normalized(value: Any) -> Any:
    if isinstance(value, dict):
        return {str(k): _normalized(v) for k, v in sorted(value.items())
                if k not in {"content_hash", "generated_at"}}
    if isinstance(value, list):
        return [_normalized(v) for v in value]
    if value is None or isinstance(value, (str, bool, int)):
        return value
    if isinstance(value, float) and value.is_integer():
        return int(value)
    raise TypeError(f"unsupported desired-state value: {type(value).__name__}")


def canonical_bytes(value: Any) -> bytes:
    return (json.dumps(_normalized(value), ensure_ascii=False, sort_keys=True,
                       separators=(",", ":")) + "\n").encode("utf-8")


def content_hash(value: Any) -> str:
    return "sha256:" + hashlib.sha256(canonical_bytes(value)).hexdigest()


def _resource_map(document: dict | None) -> dict[str, dict]:
    if not document:
        return {}
    return {item["address"]: deepcopy(item) for item in document.get("resources", [])}


def _topological(resources: dict[str, dict]) -> list[str]:
    result: list[str] = []; temporary: set[str] = set(); permanent: set[str] = set()
    def visit(address: str) -> None:
        if address in permanent: return
        if address in temporary: raise ValueError(f"dependency cycle at {address}")
        temporary.add(address)
        for dependency in sorted(resources[address].get("depends_on", [])):
            if dependency in resources: visit(dependency)
        temporary.remove(address); permanent.add(address); result.append(address)
    for address in sorted(resources): visit(address)
    return result


def validate_graph(document: dict, *, schemas: set[str] | None = None) -> dict:
    errors: list[dict] = []
    schemas = schemas or {DESIRED_SCHEMA, STATE_SCHEMA}
    if not any(matches(document.get("schema"), schema) for schema in schemas):
        errors.append({"path": "$.schema", "code": "schema"})
    if document.get("version") != VERSION:
        errors.append({"path": "$.version", "code": "version"})
    if document.get("document_kind") not in KINDS:
        errors.append({"path": "$.document_kind", "code": "document-kind"})
    resources = document.get("resources")
    if not isinstance(resources, list):
        errors.append({"path": "$.resources", "code": "type"})
        resources = []
    addresses: set[str] = set()
    for index, item in enumerate(resources):
        path = f"$.resources[{index}]"
        if not isinstance(item, dict):
            errors.append({"path": path, "code": "type"}); continue
        address = item.get("address")
        if not isinstance(address, str) or not ADDRESS_RE.fullmatch(address):
            errors.append({"path": path + ".address", "code": "address"})
        elif address in addresses:
            errors.append({"path": path + ".address", "code": "duplicate"})
        else:
            addresses.add(address)
        if not isinstance(item.get("type"), str) or not item["type"]:
            errors.append({"path": path + ".type", "code": "type"})
        if not isinstance(item.get("properties"), dict):
            errors.append({"path": path + ".properties", "code": "properties"})
        ownership = item.get("ownership", {"mode": "managed"})
        if not isinstance(ownership, dict) or ownership.get("mode") not in {"managed", "imported", "observe"}:
            errors.append({"path": path + ".ownership.mode", "code": "ownership"})
        lifecycle = item.get("lifecycle", {})
        if not isinstance(lifecycle, dict) or any(
                k not in {"prevent_destroy", "ignore_changes"} for k in lifecycle):
            errors.append({"path": path + ".lifecycle", "code": "lifecycle"})
        ignore = lifecycle.get("ignore_changes", []) if isinstance(lifecycle, dict) else []
        if not isinstance(ignore, list) or any(not isinstance(v, str) for v in ignore):
            errors.append({"path": path + ".lifecycle.ignore_changes", "code": "type"})
        dependencies = item.get("depends_on", [])
        if (not isinstance(dependencies, list) or
                any(not isinstance(value, str) for value in dependencies) or
                len(set(dependencies)) != len(dependencies)):
            errors.append({"path": path + ".depends_on", "code": "dependencies"})
        parent = item.get("parent")
        if parent is not None and not isinstance(parent, str):
            errors.append({"path": path + ".parent", "code": "parent"})
    for index, item in enumerate(resources):
        if not isinstance(item, dict): continue
        dependencies = item.get("depends_on", [])
        if not isinstance(dependencies, list): continue
        for dependency in dependencies:
            if dependency not in addresses:
                errors.append({"path": f"$.resources[{index}].depends_on",
                               "code": "unknown-dependency", "value": dependency})
        parent = item.get("parent")
        if isinstance(parent, str) and parent not in addresses:
            errors.append({"path": f"$.resources[{index}].parent",
                           "code": "unknown-parent", "value": parent})
    try: _topological({item["address"]: item for item in resources if isinstance(item, dict) and
                       isinstance(item.get("address"), str)})
    except ValueError as exc:
        errors.append({"path": "$.resources", "code": "dependency-cycle", "message": str(exc)})
    supplied = document.get("content_hash")
    calculated = content_hash(document)
    if supplied is not None and supplied != calculated:
        errors.append({"path": "$.content_hash", "code": "stale-hash",
                       "expected": calculated})
    return {"valid": not errors, "errors": errors, "content_hash": calculated,
            "resource_count": len(resources)}


def canonical_graph(document: dict) -> dict:
    value = _normalized(deepcopy(document))
    value["resources"] = sorted(value.get("resources", []), key=lambda item: item["address"])
    value["content_hash"] = content_hash(value)
    return value


def _strip_ignored(properties: dict, ignored: list[str]) -> dict:
    value = deepcopy(properties)
    for dotted in ignored:
        cursor = value
        parts = dotted.split(".")
        for part in parts[:-1]:
            cursor = cursor.get(part) if isinstance(cursor, dict) else None
            if cursor is None: break
        if isinstance(cursor, dict): cursor.pop(parts[-1], None)
    return value


def _changed(left: dict | None, right: dict | None, ignored: list[str]) -> bool:
    if left is None or right is None: return left is not right
    return _strip_ignored(left.get("properties", {}), ignored) != \
        _strip_ignored(right.get("properties", {}), ignored)


def _property_changes(before: Any, after: Any, path: str = "properties") -> list[dict]:
    if before == after: return []
    if isinstance(before, dict) and isinstance(after, dict):
        result = []
        for key in sorted(set(before) | set(after)):
            result.extend(_property_changes(before.get(key), after.get(key), f"{path}.{key}"))
        return result
    return [{"path": path, "before": before, "after": after}]


def plan(desired: dict, observed: dict, prior_state: dict | None = None,
         *, capabilities: dict[str, set[str]] | None = None) -> dict:
    """Create an immutable three-way plan.

    ``capabilities`` maps resource type to supported verbs.  Missing entries
    are planned but marked blocked, so an adapter cannot silently discard an
    operation it does not know how to implement.
    """
    for name, document in (("desired", desired), ("observed", observed)):
        result = validate_graph(document)
        if not result["valid"]: raise ValueError(f"invalid {name} graph: {result['errors']}")
    if desired["document_kind"] != observed["document_kind"]:
        raise ValueError("desired and observed document kinds differ")
    if prior_state:
        result = validate_graph(prior_state)
        if not result["valid"]: raise ValueError(f"invalid prior state: {result['errors']}")
    wanted, actual, before = map(_resource_map, (desired, observed, prior_state))
    operations: list[dict] = []
    capabilities = capabilities or {}
    desired_order = _topological(wanted)
    old_order = _topological(before) if before else []
    order_key = {address: index for index, address in enumerate(desired_order)}
    delete_key = {address: index for index, address in enumerate(reversed(old_order))}
    addresses = sorted(set(wanted) | set(actual) | set(before), key=lambda address:
        (0, order_key[address]) if address in order_key else
        ((1, delete_key[address]) if address in delete_key else (2, address)))
    for sequence, address in enumerate(addresses):
        want, have, old = wanted.get(address), actual.get(address), before.get(address)
        reference = want or old or have
        lifecycle = (want or old or {}).get("lifecycle", {})
        ignored = lifecycle.get("ignore_changes", [])
        ownership = (want or old or {}).get("ownership", {"mode": "managed"}).get("mode", "managed")
        verb, reason = "no-op", "converged"
        if want is not None and have is None:
            verb, reason = "create", "desired resource is absent"
        elif want is None and old is not None and have is not None:
            if lifecycle.get("prevent_destroy", True):
                verb, reason = "blocked", "prevent_destroy"
            else:
                verb, reason = "delete", "resource removed from desired state"
        elif want is None:
            verb, reason = "preserve", "unmanaged native resource"
        elif ownership in {"imported", "observe"}:
            verb, reason = "preserve", f"ownership mode {ownership}"
            if _changed(want, have, ignored):
                # UX-1 (BUILD5E): an edit to an observed resource is not applied; say how to make it count.
                reason += ('; the desired resource differs from the board and is not applied: set "ownership": '
                           '"managed" on it to apply the edit')
        elif _changed(want, have, ignored):
            if old is not None and _changed(old, have, ignored) and _changed(old, want, ignored):
                verb, reason = "conflict", "desired and native state both changed"
            else:
                verb, reason = "update", "managed properties differ"
        supported = capabilities.get(reference["type"], {"read"})
        if verb in {"create", "update", "delete"} and verb not in supported:
            reason = f"adapter does not support {verb} for {reference['type']}"
            intended_verb, verb = verb, "blocked"
        else:
            intended_verb = verb
        operations.append({
            "address": address, "resource_type": reference["type"], "action": verb,
            "intended_action": intended_verb, "reason": reason,
            "before_hash": content_hash(have) if have else None,
            "after_hash": content_hash(want) if want else None,
            "depends_on": (want or {}).get("depends_on", []),
            "sequence": sequence,
            "changes": _property_changes(
                _strip_ignored((have or {}).get("properties", {}), ignored),
                _strip_ignored((want or {}).get("properties", {}), ignored)),
        })
    counts = {verb: sum(op["action"] == verb for op in operations)
              for verb in ("create", "update", "delete", "no-op", "preserve", "conflict", "blocked")}
    body = {"schema": PLAN_SCHEMA, "version": VERSION,
            "document_kind": desired["document_kind"],
            "desired_hash": content_hash(desired), "observed_hash": content_hash(observed),
            "prior_state_hash": content_hash(prior_state) if prior_state else None,
            "operations": operations, "counts": counts,
            "blockers": ([{"source": "desired", **item} for item in desired.get("blockers", [])] +
                         [{"source": "observed", **item} for item in observed.get("blockers", [])])}
    body["content_hash"] = content_hash(body)
    return body


def apply_plan(plan_document: dict, desired: dict, observed: dict,
               executor: Callable[[dict, dict], dict], *, allow_blocked: bool = False) -> dict:
    """Apply a hash-bound plan through a typed adapter and return a receipt."""
    if not matches(plan_document.get("schema"), PLAN_SCHEMA) or plan_document.get("version") != VERSION:
        raise ValueError("unsupported reconciliation plan")
    supplied = plan_document.get("content_hash")
    if supplied != content_hash(plan_document): raise ValueError("plan content hash is stale")
    if plan_document.get("desired_hash") != content_hash(desired):
        raise ValueError("desired state changed after planning")
    if plan_document.get("observed_hash") != content_hash(observed):
        raise ValueError("native state changed after planning")
    unsafe = [op for op in plan_document["operations"] if op["action"] in {"conflict", "blocked"}]
    if (unsafe or plan_document.get("blockers")) and not allow_blocked:
        raise ValueError("plan contains blocked or conflicting operations")
    results = []
    by_address = _resource_map(desired)
    for operation in plan_document["operations"]:
        if operation["action"] not in {"create", "update", "delete"}: continue
        results.append(executor(operation, by_address.get(operation["address"])))
    receipt = {"schema": RECEIPT_SCHEMA, "version": VERSION,
               "generated_at": datetime.now(timezone.utc).isoformat(),
               "plan_hash": supplied, "desired_hash": content_hash(desired),
               "observed_hash_before": content_hash(observed), "results": results,
               "status": "applied" if not unsafe and not plan_document.get("blockers") else "partially-blocked"}
    receipt["content_hash"] = content_hash(receipt)
    return receipt


def state_from_observed(observed: dict, *, ownership: str = "imported") -> dict:
    result = deepcopy(observed)
    result["schema"] = STATE_SCHEMA
    result["version"] = VERSION
    result["resources"] = [
        {**item, "ownership": {"mode": ownership}}
        for item in result.get("resources", [])]
    result["source_observation_hash"] = content_hash(observed)
    return canonical_graph(result)
