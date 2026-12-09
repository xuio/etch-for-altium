from __future__ import annotations

"""Host-side schematic-bundle verify, observe plan, and check-report verify. No Altium."""

import json
from pathlib import Path
from typing import Any

from .ir_namespace import matches
from .library_state import content_hash


BUNDLE_SCHEMA = "org.etch.schematic-bundle"
INDEX_SCHEMA = "org.etch.schematic-project-index"
PLAN_SCHEMA = "org.etch.schematic-plan"
LOSS_SCHEMA = "org.etch.schematic-loss-report"
CHECK_SCHEMA = "org.etch.check-report"
CONTRACT_SCHEMA = "org.etch.compiled-contract"
VERSION = "1.0.0"
DRC_NOT_IN_DOMAIN = "etch check --drc is not in Domain 2"
WIRE_GRID_NM = 2_540_000
DUPLICATE_NET_NAME = "duplicate-net-name"


def snap_wire_grid(value: int | float) -> int:
    """Snap a nanometre coordinate to the 100 mil schematic wire grid."""
    grid = WIRE_GRID_NM
    return int(round(int(value) / grid)) * grid


def net_name_key(value: str) -> str:
    text = str(value or "")
    if "." in text and not text.startswith("."):
        tail = text.rsplit(".", 1)[-1]
        if tail and tail.replace("_", "").isalnum():
            text = tail
    return text.casefold()


def load(path: str | Path) -> dict[str, Any]:
    import json
    return json.loads(Path(path).read_text(encoding="utf-8-sig"))


def verify_document(document: dict[str, Any]) -> dict[str, Any]:
    schema = document.get("schema")
    if matches(schema, BUNDLE_SCHEMA):
        required = ("sheet_name", "native_sha256", "resources", "loss_report", "coordinate_system")
    elif matches(schema, INDEX_SCHEMA):
        required = ("project_name", "native_sha256", "sheets")
    elif matches(schema, PLAN_SCHEMA):
        required = ("desired_hash", "observed_hash", "operations", "summary")
    elif matches(schema, CHECK_SCHEMA):
        required = ("index_hash", "bundle_hashes", "native_message_count", "addressed", "unresolved", "rows")
    elif matches(schema, CONTRACT_SCHEMA):
        required = ("project_native_sha256", "index_hash", "connectivity")
    else:
        raise ValueError("unsupported schematic schema (field 'schema')")     # never echo values from the file
    if document.get("version") != VERSION:
        raise ValueError(f"unsupported schematic version (field 'version'; expected {VERSION})")
    missing = [name for name in required if name not in document]
    if missing:
        raise ValueError(f"schematic document missing {missing}")
    supplied = document.get("content_hash")
    actual = content_hash(document)
    if supplied != actual:
        raise ValueError(f"schematic hash stale: content_hash does not match the document (actual={actual})")
    return {"status": "verified", "schema": schema, "content_hash": actual, "altium_required": False}


def plan_observe(desired: dict[str, Any], observed: dict[str, Any] | None = None) -> dict[str, Any]:
    observed = observed or desired
    if not matches(desired.get("schema"), BUNDLE_SCHEMA) or not matches(observed.get("schema"), BUNDLE_SCHEMA):
        raise ValueError("plan_observe requires org.etch.schematic-bundle documents")
    verify_document(desired)
    verify_document(observed)
    wanted = {item["address"]: item for item in desired["resources"]}
    actual = {item["address"]: item for item in observed["resources"]}
    operations = []
    blockers = []
    for address in sorted(set(wanted) | set(actual)):
        want = wanted.get(address)
        have = actual.get(address)
        ownership = (want or have).get("ownership", "observe")
        if want is None:
            action, reason = "preserve", "unmanaged native resource"
        elif have is None:
            if ownership == "managed":
                action, reason = "create", "missing from native sheet"
            else:
                action, reason = "blocked", f"ownership mode {ownership} requires an existing native resource"
        elif ownership in {"observe", "imported"}:
            action, reason = "preserve", f"ownership mode {ownership}"
        elif content_hash(want.get("spec")) == content_hash(have.get("spec")):
            # Same rule as SchematicStateActions.Plan (C#): an unchanged managed object is a no-op.
            action, reason = "no-op", "desired matches observed"
        else:
            action, reason = "update", "managed spec differs"
        row = {"address": address, "name": (want or have)["name"], "action": action, "reason": reason}
        operations.append(row)
        if action in {"blocked", "conflict"}:
            blockers.append(row)
    change_count = sum(1 for item in operations if item["action"] in {"create", "update", "move", "delete", "state-update"})
    plan = {
        "schema": PLAN_SCHEMA,
        "version": VERSION,
        "desired_hash": desired["content_hash"],
        "observed_hash": observed["content_hash"],
        "operations": operations,
        "blockers": blockers,
        "summary": {
            "change_count": change_count,
            "blocker_count": len(blockers),
            "preserve_count": sum(1 for item in operations if item["action"] in {"preserve", "no-op"}),
        },
    }
    plan["content_hash"] = content_hash(plan)
    return plan


def wrap_contract(inspect: dict[str, Any], index: dict[str, Any]) -> dict[str, Any]:
    verify_document(index)
    document = {
        "schema": CONTRACT_SCHEMA,
        "version": VERSION,
        "project_native_sha256": index["native_sha256"],
        "index_hash": index["content_hash"],
        "connectivity": inspect,
        "authority": "AD26 compiled flattened connectivity captured after etch check compile; not host-invented",
    }
    document["content_hash"] = content_hash(document)
    return document


def _net_name_resources(bundles: list[dict[str, Any]]) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    for bundle in bundles:
        sheet = str(bundle.get("sheet_name") or "")
        bundle_hash = bundle.get("content_hash")
        for resource in bundle.get("resources") or []:
            spec = resource.get("spec") or {}
            kind = resource.get("kind") or spec.get("kind")
            address = resource.get("address")
            unique = spec.get("unique_id") or resource.get("name")
            if kind == "port" and spec.get("name"):
                rows.append({
                    "sheet": sheet, "bundle_hash": bundle_hash, "address": address,
                    "unique_id": unique, "kind": "port", "name": str(spec["name"]),
                })
            elif kind == "net-label" and spec.get("text"):
                rows.append({
                    "sheet": sheet, "bundle_hash": bundle_hash, "address": address,
                    "unique_id": unique, "kind": "net-label", "name": str(spec["text"]),
                })
            elif kind == "sheet-symbol":
                for entry in spec.get("entries") or []:
                    if not entry.get("name"):
                        continue
                    rows.append({
                        "sheet": sheet, "bundle_hash": bundle_hash, "address": address,
                        "unique_id": entry.get("unique_id") or entry.get("stable_id") or unique,
                        "kind": "sheet-entry", "name": str(entry["name"]),
                    })
    return rows


def duplicate_net_name_findings(bundles: list[dict[str, Any]], connectivity: dict[str, Any] | None) -> list[dict[str, Any]]:
    """Same compiled name appearing as multiple disjoint INets is a first-class finding."""
    groups: dict[str, list[dict[str, Any]]] = {}
    for net in (connectivity or {}).get("nets") or []:
        raw = str(net.get("full_name") or net.get("name") or "")
        key = net_name_key(raw)
        if not key:
            continue
        groups.setdefault(key, []).append(net)
    offenders = _net_name_resources(bundles)
    findings: list[dict[str, Any]] = []
    for key, nets in sorted(groups.items()):
        if len(nets) < 2:
            continue
        display = str(nets[0].get("full_name") or nets[0].get("name") or key)
        text = f"Duplicate net name {display} appears as {len(nets)} disjoint compiled nets"
        matches = [row for row in offenders if net_name_key(row["name"]) == key]
        if not matches:
            findings.append({
                "identity": {
                    "sheet_bundle_hash": None,
                    "ir_address": None,
                    "native_unique_id": None,
                    "callback": {"process": "etch:duplicate-net-name", "parameters": {"net": display}},
                },
                "status": "unresolved",
                "severity": "error",
                "requires_attention": True,
                "code": DUPLICATE_NET_NAME,
                "text": text,
                "reason": "compiled namesake islands; no port/label/sheet-entry in the pulled bundles",
            })
            continue
        for row in matches:
            findings.append({
                "identity": {
                    "sheet_bundle_hash": row["bundle_hash"],
                    "ir_address": row["address"],
                    "native_unique_id": row["unique_id"],
                    "callback": {
                        "process": "etch:duplicate-net-name",
                        "parameters": {"net": display, "kind": row["kind"], "sheet": row["sheet"]},
                    },
                },
                "status": "addressed",
                "severity": "error",
                "requires_attention": True,
                "code": DUPLICATE_NET_NAME,
                "text": text,
                "reason": "same name compiled as disjoint INets; hierarchical continuation or unique names required",
            })
    return findings


def merge_duplicate_net_name_findings(
    report: dict[str, Any],
    bundles: list[dict[str, Any]],
    contract: dict[str, Any] | None,
) -> dict[str, Any]:
    connectivity = (contract or {}).get("connectivity") or {}
    existing = {identity_key(row) for row in report.get("rows") or []}
    seen = {
        (row.get("code"), (row.get("identity") or {}).get("ir_address"))
        for row in report.get("rows") or []
        if row.get("code") == DUPLICATE_NET_NAME
    }
    addressed = int(report.get("addressed") or 0)
    unresolved = int(report.get("unresolved") or 0)
    added = 0
    for row in duplicate_net_name_findings(bundles, connectivity):
        marker = (row.get("code"), (row.get("identity") or {}).get("ir_address"))
        if identity_key(row) in existing or marker in seen:
            continue
        report.setdefault("rows", []).append(row)
        existing.add(identity_key(row))
        seen.add(marker)
        added += 1
        if row["status"] == "addressed":
            addressed += 1
        else:
            unresolved += 1
    report["addressed"] = addressed
    report["unresolved"] = unresolved
    if added:
        report["requires_attention"] = True
    report.pop("content_hash", None)
    report["content_hash"] = content_hash(report)
    return report


def verify_report(report: dict[str, Any], index: dict[str, Any], contract: dict[str, Any] | None = None) -> dict[str, Any]:
    if not matches(report.get("schema"), CHECK_SCHEMA):
        raise ValueError("verify_report requires org.etch.check-report")
    verify_document(report)
    verify_document(index)
    if report["index_hash"] != index["content_hash"]:
        raise ValueError(f"check report index hash stale: report={report['index_hash']} index={index['content_hash']}")
    expected = {sheet["bundle_hash"] for sheet in index["sheets"]}
    actual = set(report["bundle_hashes"])
    if expected != actual:
        raise ValueError(f"check report bundle hashes drifted: missing={sorted(expected - actual)} extra={sorted(actual - expected)}")
    if contract is not None:
        verify_document(contract)
        if report.get("compiled_contract_hash") != contract["content_hash"]:
            raise ValueError("compiled contract hash does not match the check report")
        if contract["index_hash"] != index["content_hash"]:
            raise ValueError("compiled contract is bound to a different project index")
    return {
        "status": "verified",
        "schema": CHECK_SCHEMA,
        "content_hash": report["content_hash"],
        "index_hash": report["index_hash"],
        "native_message_count": report["native_message_count"],
        "addressed": report["addressed"],
        "unresolved": report["unresolved"],
        "altium_required": False,
        "authority": "host-side hash bind of a saved check report; does not invent ERC",
    }


def identity_key(row: dict[str, Any]) -> str:
    identity = row.get("identity") or {}
    callback = identity.get("callback") or {}
    parameters = callback.get("parameters") or {}
    return "|".join((
        str(identity.get("sheet_bundle_hash") or ""),
        str(identity.get("ir_address") or ""),
        str(identity.get("native_unique_id") or ""),
        str(callback.get("process") or ""),
        json.dumps(parameters, ensure_ascii=False, sort_keys=True, separators=(",", ":")),
    ))


def new_since(current: dict[str, Any], previous: dict[str, Any]) -> list[dict[str, Any]]:
    if not matches(current.get("schema"), CHECK_SCHEMA) or not matches(previous.get("schema"), CHECK_SCHEMA):
        raise ValueError("new_since requires two org.etch.check-report documents")
    verify_document(current)
    verify_document(previous)
    seen = {identity_key(row) for row in previous["rows"]}
    return [row for row in current["rows"] if identity_key(row) not in seen]
