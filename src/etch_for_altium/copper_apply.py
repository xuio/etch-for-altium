"""design.pcb.copper.apply: write an applicable copper plan to Altium (phase-2 of the copper IR, H118).

The plan is the three-way plan from :mod:`copper_ir`. This module is the host-side half of the write:

1. the plan must be applicable and its ``plan_hash`` must match its own content and the caller's hash;
2. the desired and last-applied bundles must still hash to the plan's inputs;
3. a fresh scoped pull of the plan's actual scope must hash to ``plan.inputs.actual`` (else ``PLAN_STALE``);
4. the native action deletes the covered primitives and creates the added ones in one transaction, saves,
   reopens and returns the touched nets' copper rows (it rolls back on its own failures);
5. the touched nets' normalized hashes must equal desired, else the native backup is restored byte-exactly;
6. DRC (H172): ``drc_mode="report"`` (default) keeps the verified write and lists the new DRC rows per rule, mapped
   to IR members where the descriptor names their geometry; ``drc_mode="gate"`` restores the backup when a new row
   is not covered by the IR's ``accepted_drc`` list (or exceeds ``drc_allowed_new``) and its class blocks (H177:
   silk and same-net / pad-pad mask rows never block, a via/track-to-other-net-pad mask sliver does). Integrity failures (verify,
   stale input, native error) roll back in both modes;
7. only then the last-applied state and the receipt are written; the receipt names the one-command restore
   (:func:`restore`). ``adopt`` resolutions are IR-only.
"""
from __future__ import annotations

import hashlib
import json
import re
import shlex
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
DRC_MODES = ("report", "gate")
DRC_ROWS_PER_RULE = 3
# A DRC descriptor prints coordinates to ~1 um (mm, 3 decimals); a member maps when every printed point is this close.
DRC_MAP_TOLERANCE_NM = 1000
_DRC_OBJECT = re.compile(r"\b(Track|Arc|Via)\s*(?:on\s+layer\s+\S+\s*)?((?:\(\s*-?[\d.]+\s*(?:mm|mil)?\s*,\s*-?[\d.]+\s*(?:mm|mil)?\s*\)\s*){1,2})", re.I)
_DRC_POINT = re.compile(r"\(\s*(-?[\d.]+)\s*(mm|mil)?\s*,\s*(-?[\d.]+)\s*(mm|mil)?\s*\)", re.I)


class CopperApplyError(copper_ir.CopperInputError):
    def __init__(self, code: str, message: str, details: dict[str, Any] | None = None):
        super().__init__(code, message)
        self.details = details or {}


class Bridge(Protocol):
    def call(self, action: str, params: dict[str, Any]) -> Any: ...


def _inputs_hash(index: dict[str, dict[str, Any]]) -> str:
    return qualified_hash({k: copper_ir._hash(v) for k, v in index.items()})


WIRE_NET_KEYS = ("net", "remove_members", "add_members")


def nets_hash(nets: list[dict[str, Any]]) -> str:
    """Hash of the wire nets the native write receives (COPPER-PLANHASH1): DesignMerkle canonical form over each row's
    net/remove_members/add_members, in order. The native action recomputes it and refuses a mismatch before any write;
    plan_hash covers inputs+ops, which the native side never sees."""
    return qualified_hash([{k: row[k] for k in WIRE_NET_KEYS if k in row} for row in nets])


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
        elif op["op"] == "blocked":
            continue  # R2: a refused route keeps the net's copper and its last-applied state
        else:
            raise CopperApplyError("PLAN_OP_UNSUPPORTED", f"{op.get('address')}: op {op.get('op')} cannot be applied")
        if delta["add_members"] or delta["remove_members"]:
            nets.append({"net": copper_ir.parse_address(op["address"]), "address": op["address"], "op": op["op"],
                         "remove_members": delta["remove_members"], "add_members": delta["add_members"]})
    return sorted(nets, key=lambda row: row["address"]), adopted


def blocked_nets(plan: dict[str, Any]) -> list[dict[str, Any]]:
    """RECEIPTFIX1: the plan's blocked ops as receipt rows {address, reason, codes}, sorted by address."""
    return sorted(({"address": op["address"], "reason": op.get("reason"), "codes": list(op.get("codes") or [])}
                   for op in plan.get("ops") or [] if op.get("op") == "blocked"), key=lambda row: row["address"])


def blocked_text(receipt: dict[str, Any]) -> list[str]:
    """RECEIPTFIX1: one human line per blocked net of a receipt (the CLI prints them to stderr)."""
    return [f"blocked {row['address']} ({row.get('reason') or 'blocked'}"
            f"{': ' + ', '.join(row['codes']) if row.get('codes') else ''}); its copper and state are unchanged"
            for row in receipt.get("blocked_nets") or []]


def _grid(*indexes: dict[str, dict[str, Any]]) -> int:
    grids = {r.get("grid_nm", copper_ir.DEFAULT_GRID_NM) for index in indexes for r in index.values()}
    if len(grids) > 1:
        raise CopperApplyError("GRID_MIXED", "desired, actual and last-applied resources use different grid_nm")
    return grids.pop() if grids else copper_ir.DEFAULT_GRID_NM


def _pull(bridge: Bridge, path: str, bundle: str, scope: list[str], grid: int,
          placements: list[Any] | None = None, folds: dict[str, Any] | None = None) -> tuple[dict[str, dict[str, Any]], str]:
    """Scoped pull -> (indexed copper, native sha). ``placements`` (MOVEPADS3), when given, receives the host's
    ``copper_components`` rows (absent on an older host: left empty); ``folds`` (PULLTINY1) the pull's fold report."""
    value = bridge.call("design.pcb.pull", {"path": path, "output_directory": bundle, "select": scope})
    reply = copper_ir.pull_reply(value, scope, members=True, grid_nm=grid)
    if placements is not None and isinstance(reply["copper"].get("components"), list):
        placements.extend(reply["copper"]["components"])
    if folds is not None:
        folds.update({k: v for k, v in reply["copper"].items() if k.startswith("fold")})
    return copper_ir._index(reply["copper"]), str(value.get("native_sha256", "")).removeprefix("sha256:")


def state_components(placements: list[Any], state: dict[str, dict[str, Any]]) -> list[dict[str, Any]] | None:
    """MOVEPADS3 (H255): the copper state's ``components`` section: the pulled placement rows of the parts that own a
    pad on a managed net (a net in the new state), sorted by part. None when the pull carried no rows (older host):
    the state then has no section and plan-copper reports source none, as before."""
    if not placements:
        return None
    nets = {str(r.get("net")) for r in state.values() if isinstance(r, dict) and r.get("net")}
    rows = [row for row in placements if isinstance(row, dict) and isinstance(row.get("part"), str)
            and any(isinstance(p, dict) and p.get("net") in nets for p in row.get("pads") or [])]
    return sorted(rows, key=lambda row: row["part"])


def prior_components(last_applied: Any) -> list[dict[str, Any]] | None:
    """MOVEPADS6 (review LOW-2): the prior state's ``components`` rows, carried forward when this apply pulled no
    placements (empty scope), so the next plan can still derive moved parts. None when the prior had no section."""
    rows = copper_ir._placements(last_applied) if last_applied is not None else None
    return None if rows is None else [rows[part] for part in sorted(rows)]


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


def member_id(address: str, member: dict[str, Any]) -> str:
    """Stable id of one canonical IR member: ``<net address>/<kind>:<12 hex of its canonical form>``."""
    return copper_ir.member_id(address, member)


def accepted_list(desired: Any) -> list[dict[str, Any]]:
    """The IR's accepted-violations list (``accepted_drc`` beside ``resources`` in the desired bundle). Each entry:
    ``rule`` + ``reason`` + one of ``address`` (net address or member id) / ``object`` (exact component, whole
    descriptor token or full descriptor, or ``"*"`` for every row of the rule; see accepted_object_matches)."""
    rows = desired.get("accepted_drc", []) if isinstance(desired, dict) else []
    if not isinstance(rows, list):
        raise CopperApplyError("COPPER_ACCEPTED_INVALID", "accepted_drc must be a list")
    for index, row in enumerate(rows):
        ok = (isinstance(row, dict) and isinstance(row.get("rule"), str) and row["rule"].strip()
              and isinstance(row.get("reason"), str) and row["reason"].strip()
              and any(isinstance(row.get(k), str) and row[k].strip() for k in ("address", "object"))
              and set(row) <= {"rule", "reason", "address", "object"})
        if not ok:
            raise CopperApplyError("COPPER_ACCEPTED_INVALID", f"accepted_drc[{index}] needs rule, reason and address or object",
                                   {"index": index, "entry": row})
    return rows


def _nm(value: str, unit: str | None) -> int:
    return round(float(value) * (25_400 if (unit or "mm").lower() == "mil" else 1_000_000))


def drc_objects(descriptor: str | None) -> list[dict[str, Any]]:
    """Track/arc/via geometry a DRC descriptor prints (points in nm); other objects are not mapped."""
    out = []
    for match in _DRC_OBJECT.finditer(descriptor or ""):
        points = [[_nm(x, ux or uy), _nm(y, uy or ux)] for x, ux, y, uy in _DRC_POINT.findall(match.group(2))]
        out.append({"kind": match.group(1).lower(), "points_nm": points})
    return out


def _member_points(member: dict[str, Any]) -> list[list[int]]:
    if member["kind"] == "track":
        return [member["start_nm"], member["end_nm"]]
    return [member["center_nm"] if member["kind"] == "arc" else member["at_nm"]]


def _near(p: list[int], q: list[int]) -> bool:
    return abs(p[0] - q[0]) <= DRC_MAP_TOLERANCE_NM and abs(p[1] - q[1]) <= DRC_MAP_TOLERANCE_NM


def _member_box(member: dict[str, Any]) -> tuple[list[int], list[int]]:
    """Outer copper box of a member (nm): track = segment +- half width, arc = full circle (a superset), via = pad."""
    if member["kind"] == "track":
        half = member["width_nm"] // 2; xs = [member["start_nm"][0], member["end_nm"][0]]; ys = [member["start_nm"][1], member["end_nm"][1]]
        return [min(xs) - half, min(ys) - half], [max(xs) + half, max(ys) + half]
    if member["kind"] == "arc":
        reach = member["radius_nm"] + member["width_nm"] // 2; c = member["center_nm"]
        return [c[0] - reach, c[1] - reach], [c[0] + reach, c[1] + reach]
    half = member["diameter_nm"] // 2; c = member["at_nm"]
    return [c[0] - half, c[1] - half], [c[0] + half, c[1] + half]


def _primitive_fits(prim: dict[str, Any], net: str | None, member: dict[str, Any]) -> bool:
    """A native row object (kind, net, bounds_mm) is this member: same kind and net, the member's points lie in the
    object's bounds and the bounds lie in the member's outer box (both within DRC_MAP_TOLERANCE_NM)."""
    bounds = prim.get("bounds_mm")
    if str(prim.get("kind") or "").lower() != member["kind"] or not (isinstance(bounds, list) and len(bounds) == 4):
        return False
    if prim.get("net") and net and str(prim["net"]) != net:
        return False
    t = DRC_MAP_TOLERANCE_NM; lo = [round(min(bounds[0], bounds[2]) * 1e6), round(min(bounds[1], bounds[3]) * 1e6)]
    hi = [round(max(bounds[0], bounds[2]) * 1e6), round(max(bounds[1], bounds[3]) * 1e6)]
    box_lo, box_hi = _member_box(member)
    inside = all(lo[i] - t <= p[i] <= hi[i] + t for p in _member_points(member) for i in (0, 1))
    return inside and all(box_lo[i] - t <= lo[i] and hi[i] <= box_hi[i] + t for i in (0, 1))


def map_drc_row(row: dict[str, Any], written: list[tuple[str, dict[str, Any], str | None]]) -> tuple[list[dict[str, Any]], str | None]:
    """IR members (address + member id) a new DRC row names, from the written add members, plus the reason when
    none: the native row objects (violation primitive1/2: kind, net, bounds) first, else the geometry the
    descriptor prints. Reasons: ``no_object_geometry`` (no objects, no coordinates), ``objects_not_written``."""
    prims = [p for p in row.get("primitives") or [] if isinstance(p, dict)]
    objects = drc_objects(row.get("descriptor"))
    hits: list[dict[str, Any]] = []

    def add(kind: str, addr: str, member: dict[str, Any]) -> None:
        hit = {"object": kind, "address": addr, "member_id": member_id(addr, member)}
        if hit not in hits:
            hits.append(hit)

    for prim in prims:
        for addr, member, net in written:
            if _primitive_fits(prim, net, member):
                add(member["kind"], addr, member); break
    if not prims:
        for obj in objects:
            for addr, member, _net in written:
                points = _member_points(member)
                if member["kind"] == obj["kind"] and all(any(_near(p, q) for q in points) for p in obj["points_nm"]):
                    add(obj["kind"], addr, member); break
    if hits:
        return hits, None
    return [], ("objects_not_written" if prims or objects else "no_object_geometry")


def accepted_object_matches(obj: str, descriptor: str | None, components: list[str]) -> bool:
    """The object half of an accepted {rule, object} entry (COPPER-MAP2 B26; the native twin is
    RouteApplyGuard.AcceptedObjectMatches, same rule): ``*`` matches every row; the whole descriptor (the full
    violation key) matches its row; else a row whose primitives name components matches only an exact component
    (the primitive is the component or is owned by it: ``R1`` never matches ``R10``); a row without component
    primitives matches the object as a whole descriptor token (``R1`` in "Pad R1-1", not in "Pad R10-1"). A room row
    ("Room Definition Between Component on TopLayer ...") names its component only in the primitive. (BATCHA R3)"""
    text = str(descriptor or "")
    if obj == "*" or obj == text:
        return True
    if components:
        return obj in components
    return bool(obj) and re.search(r"(?<![A-Za-z0-9_])" + re.escape(obj) + r"(?![A-Za-z0-9_])", text) is not None


def _row_components(native_row: dict[str, Any]) -> list[str]:
    return [str(p["component"]) for p in native_row.get("primitives") or [] if isinstance(p, dict) and p.get("component")]


def _accepts(entry: dict[str, Any], row: dict[str, Any], components: list[str] = ()) -> bool:
    if str(row.get("rule") or "").casefold() != entry["rule"].casefold():
        return False
    if entry.get("object") and accepted_object_matches(entry["object"], row.get("descriptor"), list(components)):
        return True
    return bool(entry.get("address")) and any(entry["address"] in (hit["address"], hit["member_id"]) for hit in row["members"])


def accepted_wire(accepted: list[dict[str, Any]]) -> list[dict[str, str]]:
    """The object entries sent to the native write (``drc_accepted``): it counts the rows of the after-write DRC each
    matches (rule, then ``*``, the full descriptor, an exact row component or a whole descriptor token), so an entry for a row the board already had is not reported stale.
    Address entries name IR members and match new rows only."""
    return [{"rule": e["rule"], "object": e["object"]} for e in accepted if e.get("object")]


def accepted_present(native_drc: dict[str, Any], accepted: list[dict[str, Any]]) -> list[int | None]:
    """Per accepted entry: rows of the after-write DRC it matches (native ``accepted_present``), None when unknown
    (address entry, or a native build that does not count)."""
    counts = native_drc.get("accepted_present")
    counts = list(counts) if isinstance(counts, list) and len(counts) == len(accepted_wire(accepted)) else None
    out: list[int | None] = []; k = 0
    for entry in accepted:
        if entry.get("object"):
            out.append(int(counts[k]) if counts is not None else None); k += 1
        else:
            out.append(None)
    return out


def _squash(text: Any) -> str:
    return re.sub(r"[^a-z0-9]", "", str(text or "").casefold())


# Row classes (H173 amended by H177): only ``rule`` and ``mask_cross_net`` / ``mask_unclassified`` rows block in gate.
NONBLOCKING_DRC_CLASSES = ("silk", "mask_other")


def drc_row_class(native_row: dict[str, Any]) -> str:
    """Class of a native DRC row, from the rule name or else the descriptor (a renamed rule keeps Altium's descriptor
    text): ``silk`` (silk-to-silk / silk-to-solder-mask), ``mask_cross_net`` (a minimum solder mask sliver between a
    via, track or arc and a pad of another net; an unnetted pad is another net), ``mask_other`` (any other mask sliver
    pair: same net, pad-pad, via-via), ``mask_unclassified`` (a mask sliver row without both objects: blocks, fail
    closed), ``rule`` (every other rule)."""
    rule, text = _squash(native_row.get("rule")), _squash(native_row.get("descriptor"))
    if rule.startswith("silkto") or text.startswith("silkto"):
        return "silk"
    if "soldermasksliver" not in rule and not text.startswith("minimumsoldermasksliver"):
        return "rule"
    prims = [p for p in native_row.get("primitives") or [] if isinstance(p, dict)]
    kinds = [str(p.get("kind") or "").lower() for p in prims]
    if len(prims) < 2 or not all(kinds):
        return "mask_unclassified"
    copper = [p for p, k in zip(prims, kinds) if k in ("via", "track", "arc")]
    pads = [p for p, k in zip(prims, kinds) if k == "pad"]
    return "mask_cross_net" if any((c.get("net") or None) != (p.get("net") or None) for c in copper for p in pads) else "mask_other"


def drc_report(native_drc: dict[str, Any] | None, nets: list[dict[str, Any]], accepted: list[dict[str, Any]],
               mode: str) -> dict[str, Any] | None:
    """The new DRC rows grouped per rule (complete counts from the native added_by_rule, first rows with their IR
    members and class), the accepted-list matches and the rows ``gate`` refuses on (``blocking_count``: unaccepted rows
    whose class blocks, plus rows past the native cap). Offline: no bridge."""
    if native_drc is None:
        return None
    written = [(row["address"], m, row.get("net")) for row in nets for m in row["add_members"]]
    rows = []; components = []
    for native_row in native_drc.get("added") or []:
        row = {"rule": native_row.get("rule"), "descriptor": native_row.get("descriptor"), "class": drc_row_class(native_row)}
        row["blocks"] = row["class"] not in NONBLOCKING_DRC_CLASSES
        row["members"], reason = map_drc_row(native_row, written)
        if reason:
            row["unmapped"] = reason
        rows.append(row); components.append(_row_components(native_row))
    matched = [0] * len(accepted); unaccepted = []
    for row, names in zip(rows, components):
        hits = [i for i, entry in enumerate(accepted) if _accepts(entry, row, names)]
        for i in hits:
            matched[i] += 1
        row["accepted"] = bool(hits)
        if not hits:
            unaccepted.append(row)
    present = accepted_present(native_drc, accepted)
    # Complete per-rule counts come from the native added_by_rule; the rows list may be capped.
    counts = dict(native_drc.get("added_by_rule") or Counter(str(r["rule"]) for r in rows))
    by_rule = [{"rule": rule, "count": count,
                "accepted": sum(1 for r in rows if str(r["rule"]) == rule and r["accepted"]),
                "rows": [r for r in rows if str(r["rule"]) == rule][:DRC_ROWS_PER_RULE]}
               for rule, count in sorted(counts.items(), key=lambda kv: (-kv[1], kv[0]))]
    added = int(native_drc.get("added_count", len(rows)))
    complete = not native_drc.get("capped") and len(rows) >= added
    # R5: the absolute unrouted count survives a 52 -> 52 delta; `status` stays the delta verdict unless unrouted > 0.
    # `clean` follows `status`: a native reply without unrouted_total (an older worker) reports unrouted None and
    # status/clean from the delta alone, so a caller looping until clean always stops.
    total = native_drc.get("unrouted_total")
    total = [int(v) for v in total] if isinstance(total, (list, tuple)) and len(total) == 2 else None
    unrouted = total[1] if total else None
    status = "new_violations" if added else "unrouted" if unrouted else "clean"
    return {"mode": mode, "before": native_drc.get("before"), "after": native_drc.get("after"), "added_count": added,
            "by_rule": by_rule, "unaccepted_count": len(unaccepted) + (added - len(rows)),
            "blocking_count": sum(1 for r in unaccepted if r["blocks"]) + (added - len(rows)), "complete": complete,
            "capped": bool(native_drc.get("capped")),
            "accepted": [{**entry, "matched": n, "present": p} for entry, n, p in zip(accepted, matched, present)],
            "accepted_unmatched": [entry for entry, n, p in zip(accepted, matched, present) if n == 0 and not p],
            "unrouted_total": total, "unrouted": unrouted, "clean": status == "clean", "status": status}


def drc_blame(native_drc: dict[str, Any] | None, nets: list[dict[str, Any]],
              accepted: list[dict[str, Any]]) -> dict[str, dict[str, Any]] | None:
    """Partial gate mode (H182): net address -> first blocking row (rule, class, descriptor, member_id) for every
    unaccepted blocking new DRC row. None (board-level: whole rollback) when the delta is incomplete or a blocking
    row names no written member. Offline: no bridge."""
    if not native_drc:
        return None
    rows = [r for r in native_drc.get("added") or [] if isinstance(r, dict)]
    if native_drc.get("capped") or len(rows) < int(native_drc.get("added_count", len(rows))):
        return None
    written = [(row["address"], m, row.get("net")) for row in nets for m in row["add_members"]]
    blame: dict[str, dict[str, Any]] = {}
    for native_row in rows:
        cls = drc_row_class(native_row)
        if cls in NONBLOCKING_DRC_CLASSES:
            continue
        members, _reason = map_drc_row(native_row, written)
        row = {"rule": native_row.get("rule"), "descriptor": native_row.get("descriptor"), "class": cls, "members": members}
        if any(_accepts(entry, row, _row_components(native_row)) for entry in accepted):
            continue
        if not members:
            return None
        for hit in members:
            blame.setdefault(hit["address"], {"rule": row["rule"], "class": cls, "descriptor": row["descriptor"],
                                              "member_id": hit["member_id"]})
    return blame


def _native_write(bridge: Bridge, path: str, sha: str, plan_hash: str, grid: int, drc: bool,
                  accepted: list[dict[str, Any]], nets: list[dict[str, Any]]) -> dict[str, Any]:
    wire = [{k: row[k] for k in WIRE_NET_KEYS} for row in nets]
    return bridge.call(NATIVE_ACTION, {
        "path": path, "expected_sha256": sha, "plan_hash": plan_hash, "nets_hash": nets_hash(wire), "grid_nm": grid, "drc": drc,
        # The native write never refuses on DRC here: the host judges the rows (report or gate + accepted list).
        **({"drc_mode": "report"} if drc else {}),
        **({"drc_accepted": accepted_wire(accepted)} if drc and accepted_wire(accepted) else {}),
        "nets": wire})


def _error_net(exc: BaseException) -> str | None:
    """Net a refused native write names (ApiException details ``net``, e.g. COPPER_REMOVE_UNMATCHED), else None."""
    payload = getattr(exc, "payload", None)
    error = payload.get("error", payload) if isinstance(payload, dict) else None
    for source in (error, error.get("details") if isinstance(error, dict) else None,
                   error.get("data") if isinstance(error, dict) else None, getattr(exc, "details", None)):
        if isinstance(source, dict) and isinstance(source.get("net"), str):
            return source["net"]
    return None


def _failed_row(row: dict[str, Any], stage: str, code: str, reason: str, **extra: Any) -> dict[str, Any]:
    """One ``failed_nets`` row: the net, the failing stage (op / verify / drc), code, first reason and the plan op it
    dropped (its member deltas stay unwritten; the next plan shows them again)."""
    return {"net": row["net"], "address": row["address"], "stage": stage, "code": code, "reason": reason[:300],
            "dropped_ops": [{"op": row["op"], "remove_members": len(row["remove_members"]),
                             "add_members": len(row["add_members"])}], **extra}


def _rollback(bridge: Bridge, path: str, native: dict[str, Any]) -> Any:
    return bridge.call(NATIVE_ACTION, {"path": path, "rollback_backup": native["backup"],
                                       "expected_sha256": native["output_sha256"], "restore_sha256": native["input_sha256"]})


def _write_json(path: Path, value: Any) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    temp = path.with_name(path.name + ".tmp")
    temp.write_text(json.dumps(value, indent=2, sort_keys=True) + "\n", encoding="utf-8")
    os.replace(temp, path)


def apply(bridge: Bridge, path: str, plan: dict[str, Any], plan_hash: str, desired: Any, *,
          last_applied: Any = None, state_path: str | None = None, work_dir: str,
          drc: bool = True, drc_mode: str = "report", drc_allowed_new: int | None = None,
          partial: bool = False, checkpoint_keep: int = 10) -> dict[str, Any]:
    """Apply ``plan`` to the PcbDoc at ``path`` (host path). Returns the receipt; raises CopperApplyError.
    ``drc_allowed_new`` is the gate-mode count of uncovered new rows still accepted (legacy alias; prefer the
    IR's ``accepted_drc``); report mode refuses it (COPPER_DRC_MODE_CONFLICT). ``partial`` (H182) lands the nets that
    pass and returns the others as ``failed_nets`` (status ``partial``); the state file records only landed nets.
    With a state file, a clean step (no blocking DRC row) keeps a checkpoint (copper_checkpoint, H182 item 3); the last
    ``checkpoint_keep`` are kept (0 disables new checkpoints)."""
    if drc_mode not in DRC_MODES:
        raise CopperApplyError("COPPER_DRC_MODE_INVALID", f"drc_mode must be one of {', '.join(DRC_MODES)}")
    if drc_mode == "report" and drc_allowed_new is not None:
        raise CopperApplyError("COPPER_DRC_MODE_CONFLICT", "drc_allowed_new applies to drc_mode gate only")
    if drc_allowed_new is not None and drc_allowed_new < 0:
        raise CopperApplyError("COPPER_DRC_ALLOWED_INVALID", "drc_allowed_new must be >= 0")
    accepted = accepted_list(desired)
    verify_plan(plan, plan_hash)
    d, last = copper_ir._index(desired), copper_ir._index(last_applied)
    if _inputs_hash(d) != plan["inputs"]["desired"]:
        raise CopperApplyError("PLAN_STALE", "the desired bundle changed after planning")
    if _inputs_hash(last) != plan["inputs"]["last_applied"]:
        raise CopperApplyError("PLAN_STALE", "the last-applied state changed after planning")
    if copper_ir.accepted_hash(desired) != plan["inputs"].get("accepted_drc"):
        raise CopperApplyError("PLAN_STALE", "the accepted_drc waiver set changed after planning; re-plan and review it",
                               {"reason": "accepted_drc_changed"})
    nets, adopted = write_ops(plan)
    # Every net the write touches is re-pulled, also from a plan written before actual_scope listed added nets (B16).
    scope = sorted(set(plan["actual_scope"]) | {row["address"] for row in nets})
    grid = _grid(d, last)
    if nets and grid < MIN_APPLY_GRID_NM:
        raise CopperApplyError("GRID_TOO_FINE", f"grid_nm {grid} cannot verify a native write exactly; use >= {MIN_APPLY_GRID_NM}",
                               {"grid_nm": grid, "minimum_grid_nm": MIN_APPLY_GRID_NM})
    # The pull bundle is written by the host, so it is a host path beside the PcbDoc; ``work`` is local (receipt only).
    bundle = ntpath.join(ntpath.dirname(path), ".etch-copper-apply", "pull-" + plan_hash.removeprefix("sha256:")[:16])
    if scope or nets:
        # Host allowed-path + candidate rule first (403 COPPER_APPLY_CANDIDATE_ONLY): the re-pull below opens the
        # document and writes a bundle beside it, so a refused board must stop before it.
        bridge.call(NATIVE_ACTION, {"path": path, "preflight": True})
    placements: list[Any] = []  # MOVEPADS3: placements from the pre-write pull (a copper write moves no part)
    folds: dict[str, Any] = {}  # PULLTINY1: native pieces the pre-write pull folded into longer members
    fresh, sha = _pull(bridge, path, bundle, scope, grid, placements, folds) if scope else ({}, "")
    if _inputs_hash(fresh) != plan["inputs"]["actual"]:
        raise CopperApplyError("PLAN_STALE", "Altium copper changed since planning; pull and re-plan",
                               {"expected": plan["inputs"]["actual"], "actual": _inputs_hash(fresh)})
    native: dict[str, Any] = {}
    after: dict[str, str | None] = {}
    report = None
    failed: list[dict[str, Any]] = []
    if nets:
        if not sha:
            raise CopperApplyError("PULL_HASH_MISSING", "the scoped pull returned no native_sha256")
        # Partial mode (H182): a net that fails (native op error naming it, verify mismatch, gate DRC rows mapped to
        # it) is dropped; the backup is restored and the remaining nets are written again from the same input bytes,
        # until a round lands clean. Board-level failures (an error naming no planned net, an unmapped blocking row,
        # an incomplete DRC delta) still restore the whole board and raise.
        live = list(nets)
        while live:
            try:
                native = _native_write(bridge, path, sha, plan_hash, grid, drc, accepted, live)
            except Exception as exc:
                row = next((r for r in live if r["net"] == _error_net(exc)), None) if partial else None
                if row is None:
                    raise
                failed.append(_failed_row(row, "op", _error_code(exc) or "NATIVE_ERROR", str(exc)))
                live.remove(row); native = {}
                continue
            touched = [row["address"] for row in live]
            after, mismatches, artifact = verify_readback(d, native.get("nets") or [], touched, grid)
            if mismatches:
                rollback = _rollback(bridge, path, native)
                # The full desired + readback member lists go to a file in the work dir (next to the plan by default).
                verify_path = Path(work_dir) / f"verify-{plan_hash.removeprefix('sha256:')[:16]}-{len(failed)}.json" if partial \
                    else Path(work_dir) / f"verify-{plan_hash.removeprefix('sha256:')[:16]}.json"
                _write_json(verify_path, {**artifact, "plan_hash": plan_hash, "path": path})
                if not partial:
                    raise CopperApplyError("COPPER_APPLY_VERIFY_FAILED",
                                           "re-pulled copper does not equal desired; the original file was restored",
                                           {"mismatches": mismatches, "rollback": rollback, "verify_path": str(verify_path)})
                bad = {m["address"]: m for m in mismatches}
                for row in live:
                    if row["address"] in bad:
                        m = bad[row["address"]]
                        failed.append(_failed_row(row, "verify", "COPPER_APPLY_VERIFY_FAILED",
                                                  f"readback differs: {m['missing_count']} missing, {m['extra_count']} extra, "
                                                  f"{m['changed_count']} changed member(s)", verify_path=str(verify_path)))
                live = [row for row in live if row["address"] not in bad]; native = {}; after = {}
                continue
            report = drc_report(native.get("drc"), live, accepted, drc_mode)
            if report is not None and drc_mode == "gate":
                report["allowed_new"] = drc_allowed_new or 0
                if not report["complete"] or report["blocking_count"] > (drc_allowed_new or 0):
                    blame = drc_blame(native.get("drc"), live, accepted) if partial else None
                    rollback = _rollback(bridge, path, native)
                    if not blame:
                        raise CopperApplyError("COPPER_DRC_REGRESSION",
                                               f"gate: {report['blocking_count']} blocking new DRC row(s) not in accepted_drc"
                                               f"{'' if report['complete'] else ' (incomplete DRC delta)'}; the original file was restored",
                                               {"drc": report, "rollback": rollback,
                                                **({"board_level": True, "failed_nets": failed} if partial else {})})
                    for row in live:
                        if row["address"] in blame:
                            hit = blame[row["address"]]
                            failed.append(_failed_row(row, "drc", "COPPER_DRC_REGRESSION",
                                                      f"{hit['rule']} ({hit['class']}): {hit['descriptor']}"))
                    live = [row for row in live if row["address"] not in blame]; native = {}; after = {}; report = None
                    continue
            break
        nets = live
    work = Path(work_dir); stem = plan_hash.removeprefix("sha256:")[:16]
    restore_info = None
    if nets:
        restore_info = {"backup": native.get("backup"), "restore_sha256": native.get("input_sha256"),
                        "expected_sha256": native.get("output_sha256"), "state_path": state_path, "state_prior_path": None}
        if state_path and Path(state_path).exists():
            prior_copy = work / f"state-prior-{stem}.json"
            prior_copy.parent.mkdir(parents=True, exist_ok=True)
            prior_copy.write_bytes(Path(state_path).read_bytes())
            restore_info["state_prior_path"] = str(prior_copy)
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
        "schema": RECEIPT_SCHEMA, "version": copper_ir.VERSION, "status": "partial" if failed else ("applied" if nets else "ir-only"),
        "plan_hash": plan_hash, "path": path, "input_sha256": native.get("input_sha256", sha),
        "output_sha256": native.get("output_sha256", sha), "backup": native.get("backup"),
        "nets": [{"address": row["address"], "op": row["op"],
                  "before": copper_ir._hash(fresh[row["address"]]) if row["address"] in fresh else None,
                  "after": after[row["address"]], "removed": len(row["remove_members"]), "added": len(row["add_members"])}
                 for row in nets],
        "adopted": adopted, "desired_updates": [{"address": r["address"], "members_hash": r["members_hash"]} for r in adopted],
        "drc_mode": drc_mode if nets and drc else None, "drc": report, "native_changes": native.get("changes"),
        # BATCH-FIX6: pours the native write repoured (outline box overlaps the changed copper) before its DRC.
        "repoured": native.get("repoured") or [],
        "unchanged_nets": sorted(set(fresh) - written - {r["address"] for r in adopted} - {f["address"] for f in failed}),
        # RECEIPTFIX1: each net the plan blocked (e.g. a refused route) by name, with its reason and codes; its copper and
        # last-applied state are kept, so it also stays in unchanged_nets.
        "blocked_nets": blocked_nets(plan),
        # PULLTINY1: count + warnings of the pre-write pull's folded native pieces (rows in the pull reply).
        "pull_folded": {"count": folds.get("folded_native_count", 0), "warnings": folds.get("fold_warnings", [])},
        **({"partial": True, "failed_nets": failed} if partial else {}),
    }
    if state_path:
        _write_json(Path(state_path), {"schema": STATE_SCHEMA, "version": copper_ir.VERSION, "scope": copper_ir.SCOPE,
                                       "plan_hash": plan_hash, "resources": [state[k] for k in sorted(state)],
                                       **({"components": comps} if (comps := state_components(placements, state)
                                                                       if placements else prior_components(last_applied)) is not None else {})})
        receipt["state_path"] = state_path
    from . import copper_checkpoint
    receipt["checkpoint"] = copper_checkpoint.record(receipt, state_path, keep=checkpoint_keep)
    receipt_path = work / f"receipt-{stem}.json"
    if restore_info:
        receipt["restore"] = {**restore_info, "command": f"etch restore-copper --receipt {shlex.quote(str(receipt_path))}"}
    _write_json(receipt_path, receipt)
    return {**receipt, "receipt_path": str(receipt_path)}


def _error_code(exc: BaseException) -> str | None:
    """Error code of a refused bridge call (ManagedBridgeError payload or an exception with ``code``)."""
    payload = getattr(exc, "payload", None)
    if isinstance(payload, dict):
        error = payload.get("error", payload)
        if isinstance(error, dict) and isinstance(error.get("code"), str):
            return error["code"]
    code = getattr(exc, "code", None)
    return code if isinstance(code, str) else None


def restore(bridge: Bridge, receipt_file: str) -> dict[str, Any]:
    """Undo one apply from its receipt: the native action restores the sidecar backup only when the board still has
    the written bytes and the backup hashes to the pre-write bytes (both checked natively); then the last-applied
    state file goes back to its prior content (or is removed when the apply created it)."""
    try:
        receipt = json.loads(Path(receipt_file).read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise CopperApplyError("COPPER_RESTORE_RECEIPT_INVALID", f"cannot read receipt {receipt_file}: {exc}") from exc
    info = receipt.get("restore") if isinstance(receipt, dict) else None
    if receipt.get("schema") != RECEIPT_SCHEMA or not isinstance(info, dict) or not info.get("backup"):
        raise CopperApplyError("COPPER_RESTORE_RECEIPT_INVALID", "the receipt names no backup (ir-only apply or older receipt)")
    try:
        rollback = bridge.call(NATIVE_ACTION, {"path": receipt["path"], "rollback_backup": info["backup"],
                                               "expected_sha256": info["expected_sha256"], "restore_sha256": info["restore_sha256"]})
    except Exception as exc:
        if _error_code(exc) != "NATIVE_STATE_STALE":
            raise
        # The board no longer has the bytes this apply wrote (hand edit, later apply or an earlier restore): copying
        # the backup over it would discard that work, so the restore is refused and the board stays as it is.
        raise CopperApplyError("COPPER_RESTORE_BOARD_CHANGED", "the board changed since this apply; pull + plan-copper "
                               "instead, or restore the later receipt first",
                               {"expected_sha256": info["expected_sha256"], "backup": info["backup"]}) from exc
    state = None
    from . import copper_checkpoint
    copper_checkpoint.note_restore(info.get("state_path"), info.get("restore_sha256"))
    if info.get("state_path"):
        target = Path(info["state_path"])
        if info.get("state_prior_path"):
            target.write_bytes(Path(info["state_prior_path"]).read_bytes()); state = "restored"
        elif target.exists():
            target.unlink(); state = "removed"
    return {"status": "restored", "path": receipt["path"], "plan_hash": receipt.get("plan_hash"),
            "backup": info["backup"], "rollback": rollback, "state": state}


def apply_files(bridge: Bridge, path: str, plan_file: str, plan_hash: str, desired: str, *,
                state: str | None = None, work_dir: str | None = None, drc: bool = True,
                drc_mode: str = "report", drc_allowed_new: int | None = None,
                partial: bool = False, checkpoint_keep: int = 10) -> dict[str, Any]:
    """One route for `etch apply-copper` and the etch_apply_copper MCP tool. ``state`` is the last-applied file:
    read when it exists, written after a verified apply. ``work_dir`` defaults to ``<plan dir>/copper-apply``."""
    load = lambda name: json.loads(Path(name).read_text(encoding="utf-8"))
    prior = load(state) if state and Path(state).exists() else None
    work = work_dir or str(Path(plan_file).resolve().parent / "copper-apply")
    return apply(bridge, path, load(plan_file), plan_hash, load(desired), last_applied=prior, state_path=state,
                 work_dir=work, drc=drc, drc_mode=drc_mode, drc_allowed_new=drc_allowed_new,
                 partial=partial, checkpoint_keep=checkpoint_keep)
