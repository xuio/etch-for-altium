from __future__ import annotations

"""Altium-free release history over cached native snapshots and receipts."""

from copy import deepcopy
import hashlib
import json
from pathlib import Path
from pathlib import PurePosixPath, PureWindowsPath
import re
from typing import Any, Iterable

from .library_state import content_hash


HISTORY_SCHEMA = "org.etch.operations-release-history"
HISTORY_VERSION = "1.0.0"
SNAPSHOT_SCHEMA = "org.etch.project-snapshot"
SNAPSHOT_VERSION = "1.1.0"
_SHA = re.compile(r"^(?:sha256:)?([0-9a-fA-F]{64})$")
_BEFORE_HASH_KEYS = {"input_sha256", "native_sha256_before", "before_sha256", "source_sha256_before"}
_AFTER_HASH_KEYS = {"output_sha256", "native_sha256_after", "after_sha256", "source_sha256_after"}
_SUCCESS_STATUSES = {"applied", "converged", "passed", "succeeded", "success"}
_VOLATILE_HASH_KEYS = {
    "id", "artifact_id", "receipt_id", "apply_receipt_id", "source_id", "source_receipt_id", "root",
    "checkout", "checkout_root", "worktree", "computer_name",
}


class HistoryError(ValueError):
    """A fail-closed release-history input error."""


def _digest(value: str) -> str:
    match = _SHA.fullmatch(value)
    if not match:
        raise HistoryError(f"invalid SHA-256 value: {value!r}")
    return match.group(1).lower()


def _canonical(value: Any) -> str:
    return json.dumps(value, ensure_ascii=True, sort_keys=True, separators=(",", ":"))


def _volatile_hash_key(key: str) -> bool:
    """Return whether a field describes machine-local filesystem identity.

    Native paths and timestamps remain useful advisory output, but they cannot
    participate in portable history or snapshot identity. Artifact ids are also
    excluded because Operations derives them from evidence-root names and
    relative checkout paths.
    """
    lowered = key.casefold()
    return (
        lowered in _VOLATILE_HASH_KEYS
        or "mtime" in lowered
        or "hostname" in lowered
        or lowered == "host"
        or lowered.endswith("_host")
        or lowered == "path"
        or lowered.endswith("_path")
    )


def _portable_projection(value: Any) -> Any:
    if isinstance(value, dict):
        return {
            key: _portable_projection(child)
            for key, child in value.items()
            if not _volatile_hash_key(key)
        }
    if isinstance(value, list):
        return [_portable_projection(child) for child in value]
    return deepcopy(value)


def history_hash_payload(value: dict[str, Any]) -> dict[str, Any]:
    """Canonical pre-hash history content, free of checkout-local metadata."""
    payload = _portable_projection(value)
    payload.pop("content_hash", None)
    return payload


def _native_path(value: str) -> PureWindowsPath | PurePosixPath:
    return PureWindowsPath(value) if "\\" in value or re.match(r"^[A-Za-z]:", value) else PurePosixPath(value)


def _project_relative_document(project_path: str, document_path: str) -> str:
    project = _native_path(project_path)
    document = _native_path(document_path)
    try:
        relative = document.relative_to(project.parent)
    except ValueError:
        relative = document.name
    return str(relative).replace("\\", "/")


def _portable_snapshot_state(state: dict[str, Any]) -> dict[str, Any]:
    documents = state.get("documents")
    if not isinstance(documents, list):
        raise HistoryError("project snapshot documents must be an array")
    project_path = state.get("project_path")
    if not isinstance(project_path, str) or not project_path:
        raise HistoryError("project snapshot project_path is required")
    stable_documents = []
    for row in documents:
        if not isinstance(row, dict) or not isinstance(row.get("path"), str):
            raise HistoryError("project snapshot document requires path")
        stable_documents.append({
            "document": _project_relative_document(project_path, row["path"]),
            **_portable_projection({key: child for key, child in row.items() if key != "path"}),
        })
    stable_documents.sort(key=lambda row: str(row["document"]).casefold())
    return {
        "project": _native_path(project_path).name.casefold(),
        "project_sha256": state.get("project_sha256"),
        "documents": stable_documents,
        "schematic_connectivity": _portable_projection(state.get("schematic_connectivity")),
        "schematic_topology": _portable_projection(state.get("schematic_topology")),
        "variants": _portable_projection(state.get("variants")),
        "harnesses": _portable_projection(state.get("harnesses")),
        "project_parameters": _portable_projection(state.get("project_parameters")),
    }


def _state(value: dict[str, Any]) -> dict[str, Any]:
    candidate = value.get("state", value)
    if not isinstance(candidate, dict):
        raise HistoryError("project snapshot state must be an object")
    if candidate.get("schema") != SNAPSHOT_SCHEMA or candidate.get("version") != SNAPSHOT_VERSION:
        raise HistoryError(f"project snapshot must be {SNAPSHOT_SCHEMA} {SNAPSHOT_VERSION}")
    return candidate


def project_snapshot_semantic_hash(value: dict[str, Any]) -> str:
    state = _state(value)
    keys = (
        "project_path", "project_sha256", "documents", "schematic_connectivity",
        "schematic_topology", "variants", "harnesses", "project_parameters",
    )
    missing = [key for key in keys if key not in state]
    if missing:
        raise HistoryError("project snapshot semantic state is incomplete: " + ", ".join(missing))
    semantic = _portable_snapshot_state(state)
    payload = _canonical(semantic).encode()
    return hashlib.sha256(payload).hexdigest()


def validate_snapshot(value: dict[str, Any]) -> tuple[dict[str, Any], str]:
    state = _state(value)
    actual = project_snapshot_semantic_hash(value)
    supplied = value.get("semantic_hash")
    if not isinstance(supplied, str):
        raise HistoryError("project snapshot semantic_hash is required")
    if _digest(supplied) != actual:
        raise HistoryError(f"project snapshot semantic hash mismatch: supplied={supplied} actual={actual}")
    return state, actual


def _pin_identity(pin: dict[str, Any]) -> str:
    return "{}|{}|{}|harness={}".format(
        f"{pin.get('designator', '')}.{pin.get('pin', '')}".rstrip("."),
        pin.get("pin_name", ""), pin.get("sheet", ""),
        str(bool(pin.get("inferred_from_harness", False))).lower(),
    )


def _net_map(state: dict[str, Any]) -> dict[str, dict[str, Any]]:
    connectivity = state.get("schematic_connectivity")
    nets = connectivity.get("nets") if isinstance(connectivity, dict) else None
    if not isinstance(nets, list):
        raise HistoryError("project snapshot schematic_connectivity.nets must be an array")
    output: dict[str, dict[str, Any]] = {}
    for net in nets:
        if not isinstance(net, dict):
            raise HistoryError("project snapshot net must be an object")
        name = net.get("full_name") or net.get("name")
        if not isinstance(name, str) or not name or name in output:
            raise HistoryError(f"project snapshot net identity is missing or duplicated: {name!r}")
        pins = net.get("pins")
        if not isinstance(pins, list) or not all(isinstance(pin, dict) for pin in pins):
            raise HistoryError(f"project snapshot net {name!r} pins must be objects")
        output[name] = {
            "name": name,
            "harness_type": net.get("harness_type"),
            "pins": sorted(_pin_identity(pin) for pin in pins),
        }
    return output


def _document_map(state: dict[str, Any]) -> dict[str, str | None]:
    documents = state.get("documents")
    if not isinstance(documents, list):
        raise HistoryError("project snapshot documents must be an array")
    output: dict[str, str | None] = {}
    for row in documents:
        if not isinstance(row, dict) or not isinstance(row.get("path"), str):
            raise HistoryError("project snapshot document requires path")
        path = _project_relative_document(state["project_path"], row["path"])
        if path in output:
            raise HistoryError(f"project snapshot document is duplicated: {path}")
        digest = row.get("sha256")
        output[path] = _digest(digest) if isinstance(digest, str) else None
    return output


def _net_changes(before: dict[str, Any], after: dict[str, Any]) -> list[dict[str, Any]]:
    old, new = _net_map(before), _net_map(after)
    removed = set(old) - set(new)
    added = set(new) - set(old)
    changes: list[dict[str, Any]] = []
    # A name change with identical electrical members is one rename, not an
    # artificial remove+add pair. Ambiguous signatures stay separate.
    removed_by_signature: dict[str, list[str]] = {}
    added_by_signature: dict[str, list[str]] = {}
    for name in removed:
        removed_by_signature.setdefault(_canonical({"pins": old[name]["pins"], "harness_type": old[name]["harness_type"]}), []).append(name)
    for name in added:
        added_by_signature.setdefault(_canonical({"pins": new[name]["pins"], "harness_type": new[name]["harness_type"]}), []).append(name)
    for signature in sorted(set(removed_by_signature) & set(added_by_signature)):
        old_names, new_names = sorted(removed_by_signature[signature]), sorted(added_by_signature[signature])
        if len(old_names) == len(new_names) == 1:
            old_name, new_name = old_names[0], new_names[0]
            removed.remove(old_name); added.remove(new_name)
            changes.append({"change": "renamed", "before_name": old_name, "after_name": new_name, "pins": old[old_name]["pins"], "harness_type": old[old_name]["harness_type"]})
    for name in sorted(removed):
        changes.append({"change": "removed", "name": name, "before": old[name]})
    for name in sorted(added):
        changes.append({"change": "added", "name": name, "after": new[name]})
    for name in sorted(set(old) & set(new)):
        added_pins = sorted(set(new[name]["pins"]) - set(old[name]["pins"]))
        removed_pins = sorted(set(old[name]["pins"]) - set(new[name]["pins"]))
        if added_pins or removed_pins or old[name]["harness_type"] != new[name]["harness_type"]:
            changes.append({
                "change": "modified", "name": name,
                "added_pins": added_pins, "removed_pins": removed_pins,
                "before_harness_type": old[name]["harness_type"],
                "after_harness_type": new[name]["harness_type"],
            })
    return sorted(changes, key=lambda row: (row["change"], str(row.get("name") or row.get("before_name")), str(row.get("after_name", ""))))


def _topology_changes(before: dict[str, Any], after: dict[str, Any]) -> list[dict[str, Any]]:
    old, new = before.get("schematic_topology"), after.get("schematic_topology")
    if old == new:
        return []
    # Retain one deterministic resource-level change rather than inventing a
    # topology identity the native snapshot did not provide.
    return [{
        "path": "$.schematic_topology",
        "before_sha256": hashlib.sha256(_canonical(old).encode()).hexdigest(),
        "after_sha256": hashlib.sha256(_canonical(new).encode()).hexdigest(),
    }]


def semantic_release_diff(before: dict[str, Any], after: dict[str, Any]) -> dict[str, Any]:
    old, old_semantic = validate_snapshot(before)
    new, new_semantic = validate_snapshot(after)
    old_project = _native_path(str(old.get("project_path", ""))).name.casefold()
    new_project = _native_path(str(new.get("project_path", ""))).name.casefold()
    if not old_project or old_project != new_project:
        raise HistoryError("release snapshots do not describe the same logical project")
    old_docs, new_docs = _document_map(old), _document_map(new)
    document_changes = [
        {"path": path, "before_sha256": old_docs.get(path), "after_sha256": new_docs.get(path)}
        for path in sorted(set(old_docs) | set(new_docs), key=str.casefold)
        if old_docs.get(path) != new_docs.get(path)
    ]
    nets = _net_changes(old, new)
    topology = _topology_changes(old, new)
    return {
        "before_semantic_sha256": old_semantic,
        "after_semantic_sha256": new_semantic,
        "changed": bool(document_changes or nets or topology),
        "document_changes": document_changes,
        "net_changes": nets,
        "topology_changes": topology,
        "summary": {
            "changed_documents": len(document_changes),
            "added_nets": sum(row["change"] == "added" for row in nets),
            "removed_nets": sum(row["change"] == "removed" for row in nets),
            "renamed_nets": sum(row["change"] == "renamed" for row in nets),
            "modified_nets": sum(row["change"] == "modified" for row in nets),
            "topology_changes": len(topology),
        },
    }


def _walk_fields(value: Any, names: set[str]) -> Iterable[str]:
    if isinstance(value, dict):
        for key, child in value.items():
            if key in names and isinstance(child, str) and _SHA.fullmatch(child):
                yield _digest(child)
            yield from _walk_fields(child, names)
    elif isinstance(value, list):
        for child in value:
            yield from _walk_fields(child, names)


def _hash_set(state: dict[str, Any]) -> set[str]:
    output = {_digest(state["project_sha256"])} if isinstance(state.get("project_sha256"), str) else set()
    output.update(value for value in _document_map(state).values() if value is not None)
    return output


def _explicit_nets(operation: dict[str, Any]) -> list[str]:
    values: list[Any] = []
    for key in ("affected_nets", "net_names"):
        if key in operation:
            values.append(operation[key])
    impact = operation.get("impact")
    if isinstance(impact, dict) and "nets" in impact:
        values.append(impact["nets"])
    nets: list[str] = []
    for value in values:
        if not isinstance(value, list) or not all(isinstance(item, str) and item for item in value):
            raise HistoryError("plan affected-net metadata must be an array of non-empty strings")
        nets.extend(value)
    return sorted(set(nets))


def _verify_hashed_document(value: dict[str, Any], label: str) -> str:
    supplied = value.get("content_hash")
    if not isinstance(supplied, str) or content_hash(value) != supplied:
        raise HistoryError(f"{label} content_hash is missing or stale")
    return supplied


def _decision(value: dict[str, Any]) -> dict[str, Any] | None:
    candidates: list[dict[str, Any]] = []
    def visit(node: Any) -> None:
        if isinstance(node, dict):
            if node.get("schema") == "org.etch.approval-decision":
                candidates.append(node)
            for child in node.values():
                visit(child)
        elif isinstance(node, list):
            for child in node:
                visit(child)
    direct = value.get("decision")
    if isinstance(direct, dict):
        candidates.append(direct)
    else:
        visit(value)
    unique = {_canonical(candidate): candidate for candidate in candidates}
    if not unique:
        return None
    if len(unique) != 1:
        raise HistoryError("approval lineage contains multiple distinct decisions")
    candidate = next(iter(unique.values()))
    from .approval_contract import verify_decision
    verify_decision(candidate)
    return candidate


def _net_names(change: dict[str, Any]) -> set[str]:
    return {value for key in ("name", "before_name", "after_name") if isinstance((value := change.get(key)), str)}


def _release_label(row: Any, state: dict[str, Any], semantic_hash: str) -> str:
    explicit = row.parsed.get("release_id") if isinstance(row.parsed, dict) else None
    return explicit if isinstance(explicit, str) and explicit else f"snapshot@{semantic_hash[:12]}"


def _release_notes(before_label: str, after_label: str, diff: dict[str, Any], resources: list[dict[str, Any]], lineages: list[dict[str, Any]], captures: list[dict[str, Any]]) -> str:
    lines = [f"# Release {before_label} → {after_label}", "", "## Summary", ""]
    summary = diff["summary"]
    lines.append(f"- {summary['changed_documents']} document(s), {len(resources)} managed resource operation(s), and {len(diff['net_changes'])} net change(s).")
    lines += ["", "## Managed resources", ""]
    lines += [f"- `{row['address']}`: {row['action']} (`{row['plan_hash']}`)." for row in resources] or ["- None."]
    lines += ["", "## Nets", ""]
    for row in diff["net_changes"]:
        if row["change"] == "renamed":
            lines.append(f"- Renamed `{row['before_name']}` to `{row['after_name']}`.")
        else:
            lines.append(f"- {row['change'].capitalize()} `{row['name']}`.")
    if not diff["net_changes"]:
        lines.append("- None.")
    lines += ["", "## Attribution", ""]
    seen = set()
    for entry in lineages:
        key = (entry["plan_hash"], _canonical(entry.get("principal")), entry.get("channel"), entry.get("directive_ref"))
        if key in seen:
            continue
        seen.add(key)
        principal = entry.get("principal") or {"identity": "unattributed", "kind": "unknown"}
        lines.append(f"- `{entry['plan_hash']}`: {principal.get('identity')} ({principal.get('kind')}) via {entry.get('channel') or 'unknown'}; directive `{entry.get('directive_ref') or 'none'}`.")
    if not seen:
        lines.append("- None.")
    lines += ["", "## Native captures", ""]
    lines += [f"- `{row['sha256']}` — native `{row['kind']}` evidence." for row in captures] or ["- None."]
    return "\n".join(lines) + "\n"


class HistoryReader:
    """Derive release history from an Operations evidence inventory."""

    def __init__(self, config: Any):
        # Imported lazily to avoid an operations_server import cycle.
        from .operations_server import ArtifactInventory
        self.config = config
        self.inventory = ArtifactInventory(config)

    def catalog(self) -> dict[str, Any]:
        rows, integrity = self.inventory.scan()
        releases, findings = [], list(integrity)
        for row in rows:
            if row.kind != "snapshot" or not isinstance(row.parsed, dict):
                continue
            try:
                state, semantic = validate_snapshot(row.parsed)
                releases.append({
                    **row.public(), "release_id": _release_label(row, state, semantic),
                    "project_path": state.get("project_path"),
                    "project_sha256": state.get("project_sha256"),
                    "semantic_sha256": semantic,
                })
            except HistoryError as exc:
                findings.append({"code": "RELEASE_SNAPSHOT_INVALID", "artifact_id": row.id, "detail": str(exc)})
        releases.sort(key=lambda item: (str(item["project_path"]).casefold(), item["release_id"], item["id"]))
        return {
            "schema": "org.etch.operations-release-catalog", "version": HISTORY_VERSION,
            "release_count": len(releases), "releases": releases, "integrity_findings": findings,
            "authority": "on-request cached native project snapshots; no Altium object-model access",
        }

    def compare(self, before_ref: str, after_ref: str) -> dict[str, Any]:
        rows, integrity = self.inventory.scan()
        before_row = self._resolve(rows, before_ref, "before")
        after_row = self._resolve(rows, after_ref, "after")
        if before_row.id == after_row.id:
            raise HistoryError("before and after releases must be distinct snapshot artifacts")
        before_state, before_semantic = validate_snapshot(before_row.parsed)
        after_state, after_semantic = validate_snapshot(after_row.parsed)
        diff = semantic_release_diff(before_row.parsed, after_row.parsed)
        before_hashes, after_hashes = _hash_set(before_state), _hash_set(after_state)
        plans = {row.parsed.get("content_hash"): row for row in rows if row.kind == "plan" and isinstance(row.parsed, dict) and isinstance(row.parsed.get("content_hash"), str)}
        approvals: dict[str, list[Any]] = {}
        for row in rows:
            if row.kind == "approval" and isinstance(row.parsed, dict) and isinstance(row.parsed.get("plan_hash"), str):
                approvals.setdefault(row.parsed["plan_hash"], []).append(row)
        lineages, resources, captures, findings = [], [], [], []
        matched_receipts: list[Any] = []
        for receipt in rows:
            if receipt.kind != "receipt" or not isinstance(receipt.parsed, dict):
                continue
            plan_hash = receipt.parsed.get("plan_hash")
            if not isinstance(plan_hash, str) or plan_hash not in plans:
                continue
            if "apply" not in str(receipt.parsed.get("schema", "")).lower():
                continue
            if str(receipt.parsed.get("status", "")).lower() not in _SUCCESS_STATUSES:
                continue
            before_values = set(_walk_fields(receipt.parsed, _BEFORE_HASH_KEYS))
            after_values = set(_walk_fields(receipt.parsed, _AFTER_HASH_KEYS))
            if not (before_values & before_hashes and after_values & after_hashes):
                continue
            plan_row = plans[plan_hash]
            try:
                _verify_hashed_document(plan_row.parsed, "plan")
                if isinstance(receipt.parsed.get("content_hash"), str):
                    _verify_hashed_document(receipt.parsed, "apply receipt")
                decision = _decision(receipt.parsed)
                approval_row = None
                if decision is None:
                    candidates = approvals.get(plan_hash, [])
                    for candidate in candidates:
                        try:
                            _verify_hashed_document(candidate.parsed, "approval")
                            candidate_decision = _decision(candidate.parsed)
                        except (HistoryError, ValueError):
                            continue
                        if candidate_decision is not None and (receipt.parsed.get("decision_hash") in {None, candidate_decision.get("content_hash")}):
                            decision, approval_row = candidate_decision, candidate
                            break
                if decision is None:
                    raise HistoryError("matching apply receipt has no verified approval decision lineage")
                operations = plan_row.parsed.get("operations")
                if not isinstance(operations, list) or not all(isinstance(item, dict) for item in operations):
                    raise HistoryError("matching plan operations must be objects")
                lineage = {
                    "plan_hash": plan_hash,
                    "plan": plan_row.public(), "apply_receipt": receipt.public(),
                    "approval": approval_row.public() if approval_row else None,
                    "decision_hash": decision.get("content_hash"),
                    "principal": deepcopy(decision.get("principal")),
                    "channel": decision.get("channel"), "mode": decision.get("mode"),
                    "tier": decision.get("tier"), "directive_ref": decision.get("directive_ref"),
                    "policy_hash": decision.get("policy_hash"), "provider_hash": decision.get("provider_hash"),
                }
                lineages.append(lineage); matched_receipts.append(receipt)
                for operation in operations:
                    address = operation.get("address")
                    action = operation.get("action")
                    if not isinstance(address, str) or not isinstance(action, str):
                        raise HistoryError("matching plan operation requires address and action")
                    resources.append({
                        "address": address, "action": action,
                        "changes": deepcopy(operation.get("changes", [])),
                        "affected_nets": _explicit_nets(operation),
                        "plan_hash": plan_hash, "apply_receipt_id": receipt.id,
                    })
            except (HistoryError, ValueError) as exc:
                findings.append({"code": "RELEASE_LINEAGE_INVALID", "receipt_id": receipt.id, "plan_hash": plan_hash, "detail": str(exc)})
        lineages.sort(key=lambda row: (row["plan_hash"], row["apply_receipt"]["id"]))
        resources.sort(key=lambda row: (row["address"], row["action"], row["plan_hash"], row["apply_receipt_id"]))
        blame = []
        lineage_by_plan = {row["plan_hash"]: row for row in lineages}
        for change in diff["net_changes"]:
            names = _net_names(change)
            entries = []
            for resource in resources:
                if names & set(resource["affected_nets"]):
                    lineage = lineage_by_plan[resource["plan_hash"]]
                    entries.append({
                        "address": resource["address"], "action": resource["action"],
                        "plan_hash": resource["plan_hash"], "apply_receipt_id": resource["apply_receipt_id"],
                        "decision_hash": lineage["decision_hash"], "principal": lineage["principal"],
                        "channel": lineage["channel"], "tier": lineage["tier"],
                        "directive_ref": lineage["directive_ref"],
                    })
            entries.sort(key=lambda row: (row["address"], row["plan_hash"], row["apply_receipt_id"]))
            if not entries:
                findings.append({"code": "NET_CHANGE_UNATTRIBUTED", "net_change": deepcopy(change)})
            blame.append({"net_change": deepcopy(change), "entries": entries})
        for receipt in matched_receipts:
            captures.extend(self._captures(receipt, rows, findings))
        captures = sorted({(row["id"], row["sha256"]): row for row in captures}.values(), key=lambda row: (row["relative_path"], row["sha256"]))
        if diff["document_changes"] and not resources:
            findings.append({"code": "DOCUMENT_CHANGE_UNATTRIBUTED", "changed_document_count": len(diff["document_changes"])})
        before_label = _release_label(before_row, before_state, before_semantic)
        after_label = _release_label(after_row, after_state, after_semantic)
        notes = _release_notes(before_label, after_label, diff, resources, lineages, captures)
        result = {
            "schema": HISTORY_SCHEMA, "version": HISTORY_VERSION,
            "status": "clean" if not findings else "blocked",
            "before": {**before_row.public(), "release_id": before_label, "semantic_sha256": before_semantic},
            "after": {**after_row.public(), "release_id": after_label, "semantic_sha256": after_semantic},
            "semantic_diff": diff, "resource_history": resources,
            "net_blame": blame, "lineage": lineages, "native_captures": captures,
            "release_notes_markdown": notes, "findings": findings,
            "inventory_findings": integrity,
            "authority": "Altium-free comparison of cached native project snapshots plus exact hash-bound plan/apply/approval lineage; captures are linked by bytes and SHA-256 without pixel interpretation",
        }
        result["content_hash"] = content_hash(history_hash_payload(result))
        return result

    @staticmethod
    def _resolve(rows: list[Any], reference: str, label: str) -> Any:
        matches = []
        if re.fullmatch(r"[0-9a-f]{64}", reference):
            matches = [row for row in rows if row.id == reference]
        else:
            try:
                path = Path(reference).resolve(strict=True)
            except OSError as exc:
                raise HistoryError(f"{label} release snapshot does not exist: {reference}") from exc
            matches = [row for row in rows if row.path == path]
        if len(matches) != 1 or matches[0].kind != "snapshot" or not isinstance(matches[0].parsed, dict):
            raise HistoryError(f"{label} release must resolve to exactly one indexed project snapshot")
        return matches[0]

    def _captures(self, receipt: Any, rows: list[Any], findings: list[dict[str, Any]]) -> list[dict[str, Any]]:
        indexed = {row.path: row for row in rows if row.kind == "capture"}
        references: dict[Path, list[dict[str, Any]]] = {}
        self.inventory._capture_refs(receipt, receipt.parsed, references)  # same bounded native-reference policy as the inventory
        output = []
        for path, refs in sorted(references.items(), key=lambda item: str(item[0]).casefold()):
            row = indexed.get(path)
            if row is None:
                findings.append({"code": "HISTORY_NATIVE_CAPTURE_UNAVAILABLE", "receipt_id": receipt.id, "path": str(path)})
                continue
            output.append({**row.public(), "source_receipt_id": receipt.id, "source_references": refs})
        return output


def write_history(path: str | Path, value: dict[str, Any]) -> None:
    destination = Path(path)
    destination.parent.mkdir(parents=True, exist_ok=True)
    destination.write_text(json.dumps(value, ensure_ascii=False, sort_keys=True, indent=2) + "\n", encoding="utf-8", newline="\n")
