"""design.pcb.copper.apply: write an applicable copper plan to Altium (phase-2 of the copper IR, H118).

The plan is the three-way plan from :mod:`copper_ir`. This module is the host-side half of the write:

1. the plan must be applicable and its ``plan_hash`` must match its own content and the caller's hash;
2. the desired and last-applied bundles must still hash to the plan's inputs;
3. a fresh scoped pull of the plan's actual scope must hash to ``plan.inputs.actual`` (else ``PLAN_STALE``);
4. the native action deletes the covered primitives and creates the added ones in one transaction, saves,
   reopens and returns the touched nets' copper rows (it rolls back on its own failures);
5. the touched nets' normalized hashes must equal desired, else the native backup is restored byte-exactly;
6. only then the last-applied state and the receipt are written. ``adopt`` resolutions are IR-only.
"""
from __future__ import annotations

import json
import ntpath
import os
from pathlib import Path
from collections import Counter
from typing import Any, Protocol

from . import copper_ir
from .design_merkle import qualified_hash

RECEIPT_SCHEMA = "org.etch.pcb-copper-apply-receipt"
STATE_SCHEMA = "org.etch.pcb-copper-state"
NATIVE_ACTION = "design.pcb.copper.apply"
WRITE_OPS = ("add", "update", "remove")
VERIFY_SCHEMA = "org.etch.pcb-copper-apply-verify"
DIFF_LIMIT = 10
# AD26 coords are 2.54 nm and the native write refuses a round trip off by more than 2 nm, so a grid-rounded
# length reads back to itself only when grid/2 > 2 nm: a finer grid cannot verify exactly and is refused (B23).
MIN_APPLY_GRID_NM = 5


class CopperApplyError(copper_ir.CopperInputError):
    def __init__(self, code: str, message: str, details: dict[str, Any] | None = None):
        super().__init__(code, message)
        self.details = details or {}


class Bridge(Protocol):
    def call(self, action: str, params: dict[str, Any]) -> Any: ...


def _inputs_hash(index: dict[str, dict[str, Any]]) -> str:
    return qualified_hash({k: copper_ir._hash(v) for k, v in index.items()})


def verify_plan(plan: dict[str, Any], plan_hash: str) -> None:
    if plan.get("schema") != copper_ir.PLAN_SCHEMA:
        raise CopperApplyError("PLAN_INVALID", f"not an {copper_ir.PLAN_SCHEMA} plan")
    own = qualified_hash({k: plan.get(k) for k in ("inputs", "ops")})
    if plan_hash != plan.get("plan_hash") or plan_hash != own:
        raise CopperApplyError("PLAN_HASH_MISMATCH", "plan_hash does not match the plan content")
    if not plan.get("applicable"):
        raise CopperApplyError("PLAN_NOT_APPLICABLE", "the plan has unresolved drift ops; resolve each with adopt or revert")
    if not isinstance(plan.get("actual_scope"), list):
        raise CopperApplyError("PLAN_SCOPE_MISSING", "the plan has no actual_scope; re-plan with this version")


def write_ops(plan: dict[str, Any]) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    """(native net writes, IR-only adopt rows) of a plan. add/update/remove and drift+revert write Altium;
    drift+adopt changes only the IR. Nets are sorted by address; each row carries the canonical member deltas."""
    nets: list[dict[str, Any]] = []; adopted: list[dict[str, Any]] = []
    for op in plan["ops"]:
        if op["op"] in WRITE_OPS:
            delta = op
        elif op["op"] == "drift" and op.get("resolution") == "revert":
            delta = op["revert"]
        elif op["op"] == "drift" and op.get("resolution") == "adopt":
            adopted.append({"address": op["address"], "members_hash": op["desired_update"]["members_hash"]}); continue
        else:
            raise CopperApplyError("PLAN_OP_UNSUPPORTED", f"{op.get('address')}: op {op.get('op')} cannot be applied")
        if delta["add_members"] or delta["remove_members"]:
            nets.append({"net": copper_ir.parse_address(op["address"]), "address": op["address"], "op": op["op"],
                         "remove_members": delta["remove_members"], "add_members": delta["add_members"]})
    return sorted(nets, key=lambda row: row["address"]), adopted


def _grid(*indexes: dict[str, dict[str, Any]]) -> int:
    grids = {r.get("grid_nm", copper_ir.DEFAULT_GRID_NM) for index in indexes for r in index.values()}
    if len(grids) > 1:
        raise CopperApplyError("GRID_MIXED", "desired, actual and last-applied resources use different grid_nm")
    return grids.pop() if grids else copper_ir.DEFAULT_GRID_NM


def _pull(bridge: Bridge, path: str, bundle: str, scope: list[str], grid: int) -> tuple[dict[str, dict[str, Any]], str]:
    value = bridge.call("design.pcb.pull", {"path": path, "output_directory": bundle, "select": scope})
    reply = copper_ir.pull_reply(value, scope, members=True, grid_nm=grid)
    return copper_ir._index(reply["copper"]), str(value.get("native_sha256", "")).removeprefix("sha256:")


def member_diff(want: list[dict[str, Any]], got: list[dict[str, Any]], limit: int = DIFF_LIMIT) -> dict[str, Any]:
    """Members of a desired net missing from / extra in a readback, plus ``changed`` pairs: a missing and an extra
    member of one kind that differ in at most two fields (``{field: [desired, actual]}``). Lists are capped at
    ``limit``; the counts are not."""
    have = Counter(copper_ir._sort_key(m) for m in got)
    need = Counter(copper_ir._sort_key(m) for m in want)
    missing = [json.loads(k) for k in sorted((need - have).elements())]
    extra = [json.loads(k) for k in sorted((have - need).elements())]
    changed: list[dict[str, Any]] = []
    for member in list(missing):
        best = None
        for other in extra:
            if other["kind"] != member["kind"]:
                continue
            fields = {k: [member.get(k), other.get(k)] for k in sorted(set(member) | set(other)) if member.get(k) != other.get(k)}
            if len(fields) <= 2 and (best is None or len(fields) < len(best[1])):
                best = (other, fields)
        if best is not None:
            missing.remove(member); extra.remove(best[0])
            changed.append({"kind": member["kind"], "desired": member, "fields": best[1]})
    return {"missing_count": len(missing), "extra_count": len(extra), "changed_count": len(changed),
            "missing": missing[:limit], "extra": extra[:limit], "changed": changed[:limit]}


def verify_readback(desired: dict[str, dict[str, Any]], rows: list[dict[str, Any]], touched: list[str],
                    grid: int) -> tuple[dict[str, str], list[dict[str, Any]], dict[str, Any]]:
    """Compare the native readback rows of ``touched`` net addresses with ``desired`` (an index). Returns
    (address -> readback hash, mismatches with per-net member diffs, the full artifact). Offline: no bridge."""
    readback = copper_ir._index(copper_ir.from_route_rows(rows, touched, grid))
    after: dict[str, str] = {}; mismatches: list[dict[str, Any]] = []; nets: dict[str, Any] = {}
    for addr in touched:
        want, got = desired.get(addr), readback.get(addr)
        want_members = want["members"] if want else []; got_members = got["members"] if got else []
        want_hash = qualified_hash(want_members); got_hash = qualified_hash(got_members)
        after[addr] = got_hash
        nets[addr] = {"desired_hash": want_hash, "readback_hash": got_hash, "desired": want_members, "readback": got_members}
        if want_hash != got_hash:
            mismatches.append({"address": addr, "desired": want_hash, "actual": got_hash,
                               **member_diff(want_members, got_members)})
    artifact = {"schema": VERIFY_SCHEMA, "version": copper_ir.VERSION, "grid_nm": grid,
                "status": "mismatch" if mismatches else "verified", "nets": nets}
    return after, mismatches, artifact


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp")
    temp.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    os.replace(temp, path)


def apply(bridge: Bridge, path: str, plan: dict[str, Any], plan_hash: str, desired: Any, *,
          last_applied: Any = None, state_path: str | None = None, work_dir: str,
          drc: bool = True, drc_allowed_new: int = 0) -> dict[str, Any]:
    """Apply ``plan`` to the PcbDoc at ``path`` (host path). Returns the receipt; raises CopperApplyError."""
    verify_plan(plan, plan_hash)
    d, last = copper_ir._index(desired), copper_ir._index(last_applied)
    if _inputs_hash(d) != plan["inputs"]["desired"]:
        raise CopperApplyError("PLAN_STALE", "the desired bundle changed after planning")
    if _inputs_hash(last) != plan["inputs"]["last_applied"]:
        raise CopperApplyError("PLAN_STALE", "the last-applied state changed after planning")
    nets, adopted = write_ops(plan)
    # Every net the write touches is re-pulled, also from a plan written before actual_scope listed added nets (B16).
    scope = sorted(set(plan["actual_scope"]) | {row["address"] for row in nets})
    grid = _grid(d, last)
    if nets and grid < MIN_APPLY_GRID_NM:
        raise CopperApplyError("GRID_TOO_FINE", f"grid_nm {grid} cannot verify a native write exactly; use >= {MIN_APPLY_GRID_NM}",
                               {"grid_nm": grid, "minimum_grid_nm": MIN_APPLY_GRID_NM})
    work = Path(work_dir)
    # The pull bundle is written by the host, so it is a host path beside the PcbDoc; ``work`` is local (receipt only).
    bundle = ntpath.join(ntpath.dirname(path), ".etch-copper-apply", "pull-" + plan_hash.removeprefix("sha256:")[:16])
    if scope or nets:
        # Host allowed-path + candidate rule first (403 COPPER_APPLY_CANDIDATE_ONLY): the re-pull below opens the
        # document and writes a bundle beside it, so a refused board must stop before it.
        bridge.call(NATIVE_ACTION, {"path": path, "preflight": True})
    fresh, sha = _pull(bridge, path, bundle, scope, grid) if scope else ({}, "")
    if _inputs_hash(fresh) != plan["inputs"]["actual"]:
        raise CopperApplyError("PLAN_STALE", "Altium copper changed since planning; pull and re-plan",
                               {"expected": plan["inputs"]["actual"], "actual": _inputs_hash(fresh)})
    native: dict[str, Any] = {}
    after: dict[str, str | None] = {}
    if nets:
        if not sha:
            raise CopperApplyError("PULL_HASH_MISSING", "the scoped pull returned no native_sha256")
        native = bridge.call(NATIVE_ACTION, {
            "path": path, "expected_sha256": sha, "plan_hash": plan_hash, "grid_nm": grid, "drc": drc,
            "drc_allowed_new": drc_allowed_new,
            "nets": [{k: row[k] for k in ("net", "remove_members", "add_members")} for row in nets]})
        touched = [row["address"] for row in nets]
        after, mismatches, artifact = verify_readback(d, native.get("nets") or [], touched, grid)
        if mismatches:
            rollback = bridge.call(NATIVE_ACTION, {
                "path": path, "rollback_backup": native["backup"], "expected_sha256": native["output_sha256"],
                "restore_sha256": native["input_sha256"]})
            # The full desired + readback member lists go to a file in the work dir (next to the plan by default).
            verify_path = work / f"verify-{plan_hash.removeprefix('sha256:')[:16]}.json"
            _write_json(verify_path, {**artifact, "plan_hash": plan_hash, "path": path})
            raise CopperApplyError("COPPER_APPLY_VERIFY_FAILED",
                                   "re-pulled copper does not equal desired; the original file was restored",
                                   {"mismatches": mismatches, "rollback": rollback, "verify_path": str(verify_path)})
    state = dict(last)
    for row in nets:
        if row["address"] in d:
            state[row["address"]] = d[row["address"]]
        else:
            state.pop(row["address"], None)
    for row in adopted:
        state[row["address"]] = fresh[row["address"]]
    for addr, resource in fresh.items():
        if addr in d and copper_ir._hash(resource) == copper_ir._hash(d[addr]):
            state[addr] = resource                      # noop / state_refresh nets
    written = {row["address"] for row in nets}
    receipt = {
        "schema": RECEIPT_SCHEMA, "version": copper_ir.VERSION, "status": "applied" if nets else "ir-only",
        "plan_hash": plan_hash, "path": path, "input_sha256": native.get("input_sha256", sha),
        "output_sha256": native.get("output_sha256", sha), "backup": native.get("backup"),
        "nets": [{"address": row["address"], "op": row["op"],
                  "before": copper_ir._hash(fresh[row["address"]]) if row["address"] in fresh else None,
                  "after": after[row["address"]], "removed": len(row["remove_members"]), "added": len(row["add_members"])}
                 for row in nets],
        "adopted": adopted, "desired_updates": [{"address": r["address"], "members_hash": r["members_hash"]} for r in adopted],
        "drc": native.get("drc"), "native_changes": native.get("changes"),
        "unchanged_nets": sorted(set(fresh) - written - {r["address"] for r in adopted}),
    }
    if state_path:
        _write_json(Path(state_path), {"schema": STATE_SCHEMA, "version": copper_ir.VERSION, "scope": copper_ir.SCOPE,
                                       "plan_hash": plan_hash, "resources": [state[k] for k in sorted(state)]})
        receipt["state_path"] = state_path
    receipt_path = work / f"receipt-{plan_hash.removeprefix('sha256:')[:16]}.json"
    _write_json(receipt_path, receipt)
    return {**receipt, "receipt_path": str(receipt_path)}


def apply_files(bridge: Bridge, path: str, plan_file: str, plan_hash: str, desired: str, *,
                state: str | None = None, work_dir: str | None = None, drc: bool = True,
                drc_allowed_new: int = 0) -> dict[str, Any]:
    """One route for `etch apply-copper` and the etch_apply_copper MCP tool. ``state`` is the last-applied file:
    read when it exists, written after a verified apply. ``work_dir`` defaults to ``<plan dir>/copper-apply``."""
    load = lambda name: json.loads(Path(name).read_text(encoding="utf-8"))
    prior = load(state) if state and Path(state).exists() else None
    work = work_dir or str(Path(plan_file).resolve().parent / "copper-apply")
    return apply(bridge, path, load(plan_file), plan_hash, load(desired), last_applied=prior, state_path=state,
                 work_dir=work, drc=drc, drc_allowed_new=drc_allowed_new)
