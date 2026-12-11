"""Schematic writes through the IR plan path (IFACE unit 11, D3 step 2). Host-side, no Altium.

Three-way plan per SchDoc resource: last applied (the record etch wrote after its previous apply), desired, and actual
(the observed ``org.etch.schematic-bundle`` of ``schematic.refresh``). Plans compare hashes only: desired specs against
the last applied desired specs, observed specs against the last applied observed specs. The two spec shapes (apply
properties vs observe codec) are never compared with each other, so a codec difference cannot look like drift.

Producers: :func:`desired_from_operations` turns the old ``schematic.apply`` parameters into a desired document, and
:func:`desired_from_sheet_plan` turns a ``schematic.sheet_plan.plan`` / ``sheet_book`` native plan into one whose
resources carry the recorded generator (D1 amendment). :func:`change_set` turns a plan into one ``org.etch.change-set``
with a single ``schematic.apply`` child, so the write itself stays the existing promoted writer.

The routed wrapper (:func:`apply_via_plan`) is off by default; ``ETCH_SCHEMATIC_IR=1`` turns it on (live proof pending).
"""
from __future__ import annotations

import os
from pathlib import Path, PureWindowsPath
from typing import Any, Callable

from .library_state import content_hash
from .artifacts import sha256_matches

DESIRED_SCHEMA = "org.etch.schematic-desired"
PLAN_SCHEMA = "org.etch.schematic-ir-plan"
APPLIED_SCHEMA = "org.etch.schematic-applied"
VERSION = "1.0.0"
FLAG = "ETCH_SCHEMATIC_IR"
ON_DRIFT = ("block", "overwrite", "adopt")
#: Kinds whose children are addressed as ``<parent>/entry/<id>`` (sheet entries, harness entries).
ENTRY_KINDS = frozenset({"sheet-symbol", "harness-connector"})
CHANGES = frozenset({"create", "update", "delete"})


def enabled() -> bool:
    """The routed wrapper is opt-in until a VM lane proves it live."""
    return os.environ.get(FLAG, "").strip().lower() in {"1", "true", "yes", "on"}


def slug(value: str) -> str:
    """Mirror of SchematicStateActions.Slug, so IR addresses equal the observe-bundle addresses."""
    text = "".join(ch if (ch.isalnum() or ch in "._-") else "-" for ch in value.lower()).strip("-._")
    if not text or not text[0].isalpha():
        text = "item-" + text
    return text


def sheet_slug(path: str) -> str:
    return slug(PureWindowsPath(path).stem if "\\" in path else Path(path).stem)


def address(path: str, kind: str, stable_id: str) -> str:
    """``schematic/<sheet>/<kind>/<id>``: wires, buses, net labels, ports, power ports, sheet symbols, harnesses."""
    return f"schematic/{sheet_slug(path)}/{kind.lower()}/{slug(stable_id)}"


def entry_address(parent: str, stable_id: str) -> str:
    """Sheet entries and harness entries live under their symbol/connector: ``<parent>/entry/<id>``."""
    return f"{parent}/entry/{slug(stable_id)}"


def _hash(value: Any) -> str:
    return content_hash({"value": value})


def _entries(kind: str, spec: dict[str, Any] | None) -> dict[str, Any]:
    if kind not in ENTRY_KINDS or not isinstance(spec, dict) or not isinstance(spec.get("entries"), list):
        return {}
    return {str(item.get("stable_id") or item.get("unique_id")): item for item in spec["entries"] if isinstance(item, dict)}


def _seal(document: dict[str, Any]) -> dict[str, Any]:
    document.pop("content_hash", None)
    document["content_hash"] = content_hash(document)
    return document


def _resource(path: str, kind: str, stable_id: str, spec: dict[str, Any] | None, generator: dict | None = None) -> dict:
    row = {"address": address(path, kind, stable_id), "kind": kind.lower(), "stable_id": stable_id,
           "ownership": "managed", "state": "absent" if spec is None else "present"}
    if spec is not None:
        row["spec"] = spec
    if generator:
        row["generator"] = generator
    return row


def desired_from_operations(path: str, operations: list[dict[str, Any]], last_applied: dict | None = None) -> dict:
    """Old ``schematic.apply`` params -> desired document: the last applied managed set plus these edits.

    create/update set the resource's spec to the operation's properties; delete leaves an ``absent`` marker so an
    object etch never managed can still be deleted on purpose (the old flag's meaning)."""
    resources = {row["address"]: dict(row) for row in (last_applied or {}).get("resources", [])
                 if row.get("state", "present") == "present"}
    for row in resources.values():
        row.pop("desired_hash", None), row.pop("observed_hash", None)
    seen: set[str] = set()
    for op in operations:
        action = str(op.get("action", "")).lower()
        if action not in CHANGES:
            raise ValueError(f"schematic operation action must be create, update or delete (got {action!r})")
        kind, stable_id = str(op["kind"]).lower(), str(op["stable_id"])
        row = _resource(path, kind, stable_id, None if action == "delete" else dict(op.get("properties") or {}))
        if row["address"] in seen:
            raise ValueError(f"two operations address {row['address']}")
        seen.add(row["address"])
        resources[row["address"]] = row
    return _seal({"schema": DESIRED_SCHEMA, "version": VERSION, "path": path,
                  "resources": [resources[key] for key in sorted(resources)]})


def desired_from_sheet_plan(native_plan: dict[str, Any], generator_action: str = "schematic.sheet_plan.plan") -> dict:
    """A sheet_plan/sheet_book native plan -> desired document. Every resource records its generator (D1)."""
    path = native_plan.get("target_path") or native_plan.get("path") or ""
    generator = {"action": generator_action, "source_plan_hash": native_plan.get("source_plan_hash")}
    resources = []
    for op in native_plan.get("operations", []):
        spec = None if op.get("action") == "delete" else (op.get("after") or {})
        resources.append(_resource(path, str(op["kind"]), str(op["address"]), spec, generator))
    return _seal({"schema": DESIRED_SCHEMA, "version": VERSION, "path": path, "generator": generator,
                  "resources": sorted(resources, key=lambda row: row["address"])})


def _row(addr: str, kind: str, stable_id: str, action: str, reason: str, spec: Any = None, **extra: Any) -> dict:
    row = {"address": addr, "kind": kind, "stable_id": stable_id, "action": action, "reason": reason}
    if spec is not None and action in {"create", "update"}:
        row["after"] = spec
    row.update({key: value for key, value in extra.items() if value is not None})
    return row


def plan(desired: dict, observed: dict | None, last_applied: dict | None = None, *, on_drift: str = "block") -> dict:
    """Three-way plan. Rules per address (L = last applied, D = desired, O = observed):

    - D only, no O: create. D and O, no L: update (adopt the existing native object). O only: preserve (unmanaged).
    - L and O unchanged since L (no drift): D same as L -> no-op, D differs -> update, D absent/removed -> delete.
    - Drift (O changed since L, or O gone): ``on_drift`` block -> conflict (blocker); overwrite -> desired wins
      (create/update/delete); adopt -> no-op and the record re-baselines to the native object.
    - D absent and nothing native: no-op. Entry children get their own rows (create/update/delete/no-op by hash)."""
    if on_drift not in ON_DRIFT:
        raise ValueError(f"on_drift must be one of {', '.join(ON_DRIFT)}")
    wanted = {row["address"]: row for row in desired.get("resources", [])}
    prior = {row["address"]: row for row in (last_applied or {}).get("resources", [])}
    actual = {row["address"]: row for row in (observed or {}).get("resources", [])}
    rows: list[dict] = []
    for addr in sorted(set(wanted) | set(prior) | set(actual)):
        d, last, o = wanted.get(addr), prior.get(addr), actual.get(addr)
        ref = d or last or o
        kind, stable_id = ref.get("kind", ""), ref.get("stable_id") or ref.get("name") or addr.rsplit("/", 1)[-1]
        present = d is not None and d.get("state", "present") == "present"
        spec = d.get("spec") if present else None
        if last is None:
            if d is None:
                rows.append(_row(addr, kind, stable_id, "preserve", "unmanaged native resource"))
            elif present:
                rows.append(_row(addr, kind, stable_id, "update" if o else "create",
                                 "adopt the existing native object" if o else "missing from native sheet", spec,
                                 generator=d.get("generator")))
            else:
                rows.append(_row(addr, kind, stable_id, "delete" if o else "no-op",
                                 "explicit delete" if o else "already absent"))
            continue
        drift = o is None or _hash(o.get("spec")) != last.get("observed_hash")
        changed = not present or _hash(spec) != last.get("desired_hash")
        if not drift:
            action = ("update" if changed else "no-op") if present else "delete"
            reason = {"update": "desired differs from last applied", "no-op": "desired matches last applied",
                      "delete": "removed from desired"}[action]
        elif o is None and not present:
            action, reason = "no-op", "already absent natively"
        elif on_drift == "adopt":
            action, reason = "no-op", "native drift adopted"
        elif on_drift == "overwrite":
            action = ("create" if o is None else "update") if present else "delete"
            reason = "native drift overwritten by desired"
        else:
            action = "conflict"
            reason = "managed object deleted natively" if o is None else "managed object changed natively since last apply"
        rows.append(_row(addr, kind, stable_id, action, reason, spec, generator=(d or {}).get("generator")))
        if present and action in {"update", "create", "no-op"}:
            before, after = _entries(kind, (last or {}).get("spec")), _entries(kind, spec)
            for key in sorted(set(before) | set(after)):
                sub = ("create" if key not in before else "delete" if key not in after
                       else "no-op" if _hash(before[key]) == _hash(after[key]) else "update")
                rows.append(_row(entry_address(addr, key), "entry", key, sub, "entry of " + kind))
    blockers = [row for row in rows if row["action"] == "conflict"]
    counts: dict[str, int] = {}
    for row in rows:
        counts[row["action"]] = counts.get(row["action"], 0) + 1
    return _seal({
        "schema": PLAN_SCHEMA, "version": VERSION, "path": desired.get("path"),
        "desired_hash": desired.get("content_hash"), "observed_hash": (observed or {}).get("content_hash"),
        "observed_native_sha256": (observed or {}).get("native_sha256"),
        "last_applied_hash": (last_applied or {}).get("content_hash"), "on_drift": on_drift,
        "operations": rows, "blockers": blockers,
        "summary": {"change_count": sum(1 for row in rows if row["action"] in CHANGES and row["kind"] != "entry"),
                    "blocker_count": len(blockers), "actions": dict(sorted(counts.items()))},
    })


def apply_operations(ir_plan: dict) -> list[dict]:
    """The ``schematic.apply`` operations of a plan (entry rows ride inside their parent's properties)."""
    result = []
    for row in ir_plan["operations"]:
        if row["action"] not in CHANGES or row["kind"] == "entry":
            continue
        op = {"action": row["action"], "stable_id": row["stable_id"], "kind": row["kind"]}
        if row["action"] != "delete":
            op["properties"] = row.get("after") or {}
        result.append(op)
    return result


def change_set(ir_plan: dict, path: str, expected_sha256: str | None, *, action: str = "schematic.apply") -> dict:
    """One ``org.etch.change-set`` with a single ``schematic.apply`` (or ``harness.apply``, same params) child bound
    to the observed native hash."""
    if action not in {"schematic.apply", "harness.apply"}:
        raise ValueError(f"{action} is not a schematic IR writer")
    if ir_plan["blockers"]:
        raise ValueError(f"plan has {len(ir_plan['blockers'])} blocker(s); resolve them or re-plan with on_drift")
    ops = apply_operations(ir_plan)
    params: dict[str, Any] = {"path": path, "operations": ops}
    if expected_sha256:
        params["expected_sha256"] = expected_sha256
    if any(op["action"] == "delete" for op in ops):
        params["allow_delete"] = True
    resource = {"id": "sheet", "kind": "SchDoc", "path": path}
    if expected_sha256:
        resource["expected_sha256"] = expected_sha256
    return {"schema": "org.etch.change-set", "version": "1.0.0",
            "change_set_id": "schir-" + ir_plan["content_hash"].split(":")[-1][:16],
            "resources": [resource],
            "operations": [{"id": action.replace(".", "-"), "action": action, "resources": ["sheet"],
                            "depends_on": [], "params": params}]}


def applied_record(desired: dict, observed_after: dict, ir_plan: dict, receipt: dict | None = None) -> dict:
    """The last-applied record written after a converged apply: per managed address the desired and observed hashes."""
    actual = {row["address"]: row for row in observed_after.get("resources", [])}
    adopted = {row["address"] for row in ir_plan["operations"] if row["action"] == "no-op"}
    rows = []
    for row in desired.get("resources", []):
        if row.get("state", "present") != "present":
            continue
        o = actual.get(row["address"])
        if o is None and row["address"] not in adopted:
            raise ValueError(f"apply did not converge: {row['address']} is missing from the observed sheet")
        rows.append({**{k: v for k, v in row.items() if k not in {"desired_hash", "observed_hash"}},
                     "desired_hash": _hash(row.get("spec")), "observed_hash": _hash((o or {}).get("spec"))})
    return _seal({"schema": APPLIED_SCHEMA, "version": VERSION, "path": desired.get("path"),
                  "plan_hash": ir_plan["content_hash"], "native_sha256": observed_after.get("native_sha256"),
                  "receipt": stable_receipt(receipt), "resources": rows})


def stable_receipt(result: dict | None) -> dict | None:
    """The part of a ``design.state.apply`` reply the sealed last-applied record keeps: identities, hashes,
    statuses and the backup root. Timings (``elapsed_ms``) and per-operation native payloads are volatile and may
    be non-integral floats, which the canonical hash forbids; the full reply stays in the wrapper's ``result``."""
    if not isinstance(result, dict):
        return None
    native = result.get("native_result") if isinstance(result.get("native_result"), dict) else {}
    receipt = {key: result[key] for key in ("status", "plan_hash", "converged") if key in result}
    receipt.update({key: native[key] for key in ("change_set_id", "backup_root") if key in native})
    if "plan_hash" in native:
        receipt["native_plan_hash"] = native["plan_hash"]
    operations = [{key: op[key] for key in ("operation", "action", "status") if key in op}
                  for op in native.get("operations") or [] if isinstance(op, dict)]
    if operations:
        receipt["operations"] = operations
    return receipt


def design_state_apply(call: Callable[[str, dict], dict], cs: dict, project_path: str) -> tuple[str, dict]:
    """``design.state.plan`` + ``design.state.apply`` in change-set-only mode (no desired_state_path: schematic
    geometry is not a design-state scope value). Backup, rollback and reopen readback come from the engine."""
    planned = call("design.state.plan", {"project_path": project_path, "change_set": cs})
    body = planned.get("result", planned) or {}
    plan_hash = body.get("plan_hash")
    if plan_hash:
        applied = call("design.state.apply", {"project_path": project_path, "change_set": cs,
                                              "expected_plan_hash": plan_hash})
    else:
        applied = call("design.state.apply", {"plan_id": body["plan_id"]})
    return plan_hash or body.get("plan_id"), applied


def apply_producer(call: Callable[[str, dict], dict], producer: dict, project_path: str) -> dict:
    """Apply a ``schematic.sheet_plan.plan`` / ``schematic.sheet_book.plan`` ``emit_change_set`` producer through
    ``design.state`` (change-set-only). Gaps withhold the change set; the generator rides along in the reply."""
    if not producer or producer.get("change_set") is None:
        raise ValueError("no change set: " + "; ".join((producer or {}).get("gaps") or ["producer missing"]))
    plan_hash, applied = design_state_apply(call, producer["change_set"], project_path)
    return {"status": "applied", "route": "ir", "design_state_plan_hash": plan_hash,
            "generator": producer.get("generator"), "generated_objects": len(producer.get("generated_objects") or []),
            "result": applied.get("result", applied)}


def apply_via_plan(call: Callable[[str, dict], dict], params: dict, *, observe: Callable[[str], dict],
                   last_applied: dict | None = None, on_drift: str = "block", action: str = "schematic.apply",
                   project_path: str | None = None) -> dict:
    """The routed ``schematic.apply`` / ``harness.apply``: observe -> desired from the old params -> three-way
    plan -> change set -> ``design.state.plan`` + ``design.state.apply`` (change-set-only) -> observe again ->
    last-applied record. ``call(action, params)`` is the bridge; ``observe(path)`` returns the observed bundle.
    ``project_path`` defaults to the sheet path (a label only in a change-set-only design-state plan)."""
    if params.get("compare"):
        return call("schematic.plan", params)       # compare=true is a read; the old route stays authoritative
    path = params["path"]
    observed = observe(path)
    expected, if_hash = params.get("expected_sha256"), params.get("if_hash")   # HINTS-1: either name, one hash
    if expected and if_hash and not sha256_matches(str(expected), str(if_hash)):
        raise ValueError("INVALID_PARAMS: if_hash and expected_sha256 differ; pass one of them")
    expected = expected or if_hash
    if expected and observed.get("native_sha256") and not sha256_matches(expected, str(observed["native_sha256"])):
        raise ValueError("SCHDOC_HASH_STALE: if_hash/expected_sha256 does not match the observed sheet")
    desired = desired_from_operations(path, params.get("operations") or [], last_applied)
    ir_plan = plan(desired, observed, last_applied, on_drift=on_drift)
    if any(op["action"] == "delete" for op in apply_operations(ir_plan)) and not params.get("allow_delete"):
        raise ValueError("DELETE_NOT_ALLOWED: the plan deletes objects; pass allow_delete=true as before")
    if ir_plan["blockers"]:                 # also when nothing else changes: a conflict is never a quiet no-op
        names = ", ".join(row["address"] for row in ir_plan["blockers"][:5])
        raise ValueError(f"SCHEMATIC_DRIFT_CONFLICT: plan has {len(ir_plan['blockers'])} blocker(s) ({names}); "
                         "the managed objects changed natively since the last apply; re-run with "
                         "on_drift=overwrite (desired wins) or on_drift=adopt (keep the native edit)")
    if not apply_operations(ir_plan):
        reply = {"status": "no-op", "plan": ir_plan["summary"], "plan_hash": ir_plan["content_hash"], "route": "ir"}
        if any(row["reason"] == "native drift adopted" for row in ir_plan["operations"]):
            # adopt writes nothing to the sheet but moves the baseline, so the next block run sees no drift
            reply["status"] = "adopted"
            reply["applied"] = applied_record(desired, observed, ir_plan, receipt=(last_applied or {}).get("receipt"))
        return reply
    cs = change_set(ir_plan, path, observed.get("native_sha256"), action=action)
    plan_hash, applied = design_state_apply(call, cs, project_path or path)
    record = applied_record(desired, observe(path), ir_plan, receipt=applied.get("result", applied))
    return {"status": "applied", "route": "ir", "plan": ir_plan["summary"], "plan_hash": ir_plan["content_hash"],
            "design_state_plan_hash": plan_hash, "applied": record, "result": applied.get("result", applied)}


def compact(ir_plan: dict, limit: int = 20) -> dict:
    """CLI/MCP reply: counts, blockers and the first changed rows; the full plan stays in the file."""
    changed = [{k: row[k] for k in ("address", "action", "reason")} for row in ir_plan["operations"]
               if row["action"] not in {"no-op", "preserve"}]
    return {"schema": PLAN_SCHEMA, "plan_hash": ir_plan["content_hash"], "summary": ir_plan["summary"],
            "blockers": ir_plan["blockers"][:limit], "changes": changed[:limit], "truncated": len(changed) > limit}



def record_path(state_dir: Path, path: str) -> Path:
    """Local last-applied record of one host SchDoc: ``<state_dir>/schematic-ir/<sheet>-<hash12>.applied.json``."""
    import hashlib
    digest = hashlib.sha256(path.lower().encode("utf-8")).hexdigest()[:12]
    return Path(state_dir) / "schematic-ir" / f"{sheet_slug(path)}-{digest}.applied.json"


def bridge_observer(bridge: Any, workdir: Path) -> Callable[[str], dict]:
    """``observe(path)`` through the bridge: schematic.refresh to a bundle beside the sheet, then download it."""
    import json
    import ntpath

    from .etch_daily import _PROBE_SHA
    from .managed_bridge import ManagedBridgeError
    from urllib.parse import urlencode

    def observe(path: str) -> dict:
        bundle = ntpath.splitext(path)[0] + ".ir-observed.json"
        bridge.call("schematic.refresh", {"path": path, "bundle_path": bundle})
        try:
            bridge._request_bytes("/v1/artifacts/content?" + urlencode({"path": bundle, "sha256": _PROBE_SHA}))
            raise ValueError(f"the host did not hash {bundle}")
        except ManagedBridgeError as exc:
            error = (exc.payload or {}).get("error") or {}
            sha = ((error.get("details") or {}) if isinstance(error, dict) else {}).get("actual")
            if not sha:
                raise
        local = Path(workdir) / (sheet_slug(path) + ".observed.json")
        local.parent.mkdir(parents=True, exist_ok=True)
        bridge.download_artifact(bundle, str(sha).lower(), local)
        return json.loads(local.read_text(encoding="utf-8-sig"))

    return observe


def routed_apply(bridge: Any, params: dict, state_dir: Path | None = None, action: str = "schematic.apply") -> dict:
    """``schematic.apply`` / ``harness.apply`` with ``ETCH_SCHEMATIC_IR=1``: the IR route with the local
    last-applied record."""
    import json
    if state_dir is None:
        from .etch_daily import load_settings
        state_dir = load_settings().state_dir
    path = params["path"]
    record = record_path(Path(state_dir), path)
    last = json.loads(record.read_text(encoding="utf-8")) if record.is_file() else None
    reply = apply_via_plan(lambda action, values: bridge.call_job(action, values),
                           {k: v for k, v in params.items() if k not in {"on_drift", "project_path"}},
                           observe=bridge_observer(bridge, record.parent / "observed"), last_applied=last,
                           on_drift=params.get("on_drift", "block"), action=action,
                           project_path=params.get("project_path"))
    if reply.get("applied"):
        record.parent.mkdir(parents=True, exist_ok=True)
        record.write_text(json.dumps(reply.pop("applied"), indent=2, sort_keys=True), encoding="utf-8")
        reply["last_applied_path"] = str(record)
    return reply


def desired_from_any(document: dict, path: str, last_applied: dict | None = None) -> dict:
    """``etch release plan --scope schematic`` input: a desired document, old schematic.apply params
    (``{path, operations}``) or a sheet_plan/sheet_book native plan (``source_plan_hash`` + addressed operations)."""
    if document.get("schema") == DESIRED_SCHEMA:
        return document
    if "source_plan_hash" in document:
        return desired_from_sheet_plan({"target_path": path, **document})
    if isinstance(document.get("operations"), list):
        return desired_from_operations(document.get("path") or path, document["operations"], last_applied)
    raise ValueError("desired must be an org.etch.schematic-desired document, schematic.apply params or a sheet plan")


def plan_files(path: str, desired_path: Path, observed_path: Path | None, last_path: Path | None,
               on_drift: str = "block", out: Path | None = None) -> dict:
    """Offline three-way plan from local files (no Altium); the full plan goes to ``out`` when given."""
    import json
    read = lambda p: json.loads(Path(p).read_text(encoding="utf-8-sig"))     # noqa: E731
    last = read(last_path) if last_path else None
    observed = read(observed_path) if observed_path else None
    ir_plan = plan(desired_from_any(read(desired_path), path, last), observed, last, on_drift=on_drift)
    reply = compact(ir_plan)
    if out:
        Path(out).write_text(json.dumps(ir_plan, indent=2, sort_keys=True), encoding="utf-8")
        reply["plan_path"] = str(out)
    if not ir_plan["blockers"] and apply_operations(ir_plan):
        reply["change_set"] = change_set(ir_plan, path, ir_plan.get("observed_native_sha256"))
    return reply
