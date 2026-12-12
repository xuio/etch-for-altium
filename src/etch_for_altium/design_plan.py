from __future__ import annotations

"""Independent Python cross-check for the native IR-v2 PcbDoc planner."""

from copy import deepcopy
import json
import math
from pathlib import Path
from typing import Any

from . import project_state
from . import etch_lengths
from . import route_writer
from .etch_lengths import _round_div
from .design_merkle import VERSION, qualified_hash, read_collections, verify_bundle


PLAN_SCHEMA = "org.etch.design-plan"
APPROVAL_REQUEST_SCHEMA = "org.etch.design-approval-request"
APPROVAL_LEDGER_SCHEMA = "org.etch.design-approval-ledger"
PROMOTED = {"route", "layer-stack", "rule", "class", "via-profile", "impedance-profile", "differential-pair", "from-to", "xsignal", "room", "polygon", "polygon-manager", "keepout", "dimension", "document", "grid", "guide", "layer-set", "text", "fill", "region"}
PROMOTED_RULE_KINDS = {
    "eRule_Clearance", "eRule_ParallelSegment", "eRule_MaxMinWidth", "eRule_DifferentialPairsRouting",
    "eRule_MaxMinLength", "eRule_MatchedLengths", "eRule_DaisyChainStubLength", "eRule_PolygonConnectStyle",
    "eRule_ShortCircuit", "eRule_ViasUnderSMD", "eRule_ComponentClearance", "eRule_MaxMinImpedance",
    "eRule_MaxMinHoleSize", "eRule_TestPointStyle", "eRule_AssyTestPointStyle", "eRule_TestPointUsage",
    "eRule_AssyTestPointUsage", "eRule_SMDToCorner", "eRule_SMDToPlane", "eRule_MaxMinHeight",
}


def build_pcb_plan(desired_root: Path, observed_root: Path, migration_fingerprint: str,
                   granted_approvals: list[dict[str, Any]] | None = None, state: dict[str, Any] | None = None,
                   import_state: bool = False) -> dict[str, Any]:
    """`state` (OWN-1): the project state document (project_state.load); None plans without a state file (legacy)."""
    desired_manifest = _manifest(desired_root)
    observed_manifest = _manifest(observed_root)
    if desired_manifest.get("document_kind") != "pcbdoc" or observed_manifest.get("document_kind") != "pcbdoc":
        raise ValueError("design PCB planning requires two pcbdoc manifests")
    if desired_manifest["native"]["provider_fingerprint"] != observed_manifest["native"]["provider_fingerprint"]:
        raise ValueError("desired and observed provider fingerprints differ")
    if desired_manifest["policy_hash"] != observed_manifest["policy_hash"]:
        raise ValueError("desired and observed policy hashes differ")
    _require_hash(migration_fingerprint, "migration registry fingerprint")
    _require_loss_complete(desired_root, "desired")
    _require_loss_complete(observed_root, "observed")
    desired = _index(read_collections(desired_root / "manifest.json", desired_root))
    observed = _index(read_collections(observed_root / "manifest.json", observed_root))
    # OWN-1: ownership of state-backed kinds comes from the state rows; an adopt of such a kind is a state-only write.
    imported_addresses: list[str] = []
    declared, adoptable = DECLARED_OWNERSHIP, ADOPTABLE
    if state is not None:
        observed, imported_addresses = project_state.overlay(observed, project_state.validate(state))
        declared, adoptable = DECLARED_OWNERSHIP - project_state.STATE_BACKED, ADOPTABLE | project_state.STATE_BACKED
    granted = {_approval_key(row) for row in (granted_approvals or []) if _require_tuple(row)}
    # B17FIX2: rule scopes compare in normalized form with the observed board unit (suffixed desired vs bare stored;
    # the C# twin DesignPlanCore.Build agrees).
    units = (observed.get("pcb/document/main") or {}).get("spec", {}).get("units")
    board_unit = units if isinstance(units, str) else None
    operations: list[dict[str, Any]] = []
    blockers: list[dict[str, Any]] = []
    warnings: list[dict[str, Any]] = []
    approvals: list[dict[str, Any]] = []
    desired_nets = {address for address in desired if address.startswith("pcb/net/")}
    for address in sorted(desired):
        after = desired[address]
        if after.get("ownership") != "managed":
            continue
        before = observed.get(address)
        if (after.get("resource_type") == "polygon-manager" and before is None
                and not after.get("spec", {}).get("order", [])):
            continue
        changes = _changes(before, after, board_unit)
        # observe -> managed with nothing else changed is an adopt (ADOPT-NOOP; the C# twin DesignPlanCore agrees).
        # A declared-ownership family (component, polygon, polygon-manager, layer-stack) is never an adopt: its "managed" only authorizes this plan's writes.
        adopt = (not changes and before is not None and before.get("ownership") != "managed"
                 and route_writer.resource_type(after) not in declared)
        if not changes and not adopt:
            continue
        if adopt:
            changes.append({"path": "/ownership", "before": before.get("ownership"), "after": "managed"})
        before_hash = qualified_hash(before) if before is not None else None
        after_hash = qualified_hash(after)
        risk = _risk(route_writer.resource_type(after))
        approval = _approval(address, risk, before_hash, after_hash)
        approved = _approval_key(approval) in granted
        resource_type = route_writer.resource_type(after)
        operation = {
            "address": address,
            "action": "adopt" if adopt else "create" if before is None else "update",
            "before_hash": before_hash,
            "after_hash": after_hash,
            "risk": risk,
            "required_approvals": [deepcopy(approval)],
            "changes": changes,
        }
        if resource_type == route_writer.RESOURCE_TYPE:
            # H256: the writer's member delta (the C# twin DesignPlanCore.RouteDelta agrees).
            operation["route_delta"] = route_writer.route_delta(before, after)
        operations.append(operation)
        if approved:
            approvals.append(deepcopy(approval))
        _layer_removals(address, before, after, operation, warnings)
        promoted = _is_promoted(after, resource_type)
        unwritable = (f"ADOPT_NOT_STORABLE: ownership of resource_type={resource_type} cannot be stored by the writer: "
                      "the family has no native per-object field for the etch ownership key (only text, fill, region, "
                      "keepout and dimension do); change the resource or leave it observe"
                      if adopt and resource_type not in adoptable else _unwritable_change(resource_type, changes))
        code = None
        if unwritable is None and _sets_unreadable_active_layer(after):
            code, unwritable = "PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE", ACTIVE_LAYER_UNREADABLE
        if unwritable is None and (in_use := _removed_layer_in_use(before, after)) is not None:
            code, unwritable = "LAYER_IN_USE", in_use
        if unwritable is None and (plane := _removed_plane(before, after)) is not None:
            code, unwritable = "LAYER_REMOVE_PLANE_UNSUPPORTED", plane
        if unwritable is None and resource_type == route_writer.RESOURCE_TYPE \
                and (refused := route_writer.unwritable(address, before, after, desired_nets)) is not None:
            code, unwritable = refused
        if not promoted or not approved or unwritable is not None:
            blocker = deepcopy(operation)
            blocker["action"] = "blocked"
            blocker["reason"] = unwritable or (f"writer not promoted for resource_type={resource_type}"
                                               if not promoted else "exact approval tuple is absent")
            if code is not None:
                blocker["code"] = code
            blockers.append(blocker)
    replace_collections = {resource.get("resource_type") for resource in desired.values()
                           if resource.get("ownership") == "managed" and resource.get("resource_type") in {"grid", "guide", "layer-set", "keepout", "dimension"}}
    if any(resource.get("ownership") == "managed" and resource.get("resource_type") == "polygon-manager"
           for resource in desired.values()):
        replace_collections.add("polygon")
    for address in sorted(observed):
        before = observed[address]; resource_type = before.get("resource_type", "")
        managed_owned = resource_type in {"polygon", "keepout", "dimension", "text", "fill", "region"} and before.get("ownership") == "managed"
        if (resource_type not in replace_collections and not managed_owned) or address in desired:
            continue
        # A footprint's own keepout belongs to its component; the keepout writer never removes it.
        if resource_type in {"keepout", "dimension"} and before.get("altium", {}).get("component_key") is not None:
            continue
        before_hash = qualified_hash(before); risk = _risk(resource_type)
        approval = _approval(address, risk, before_hash, None); approved = _approval_key(approval) in granted
        operation = {"address": address, "action": "delete", "before_hash": before_hash, "after_hash": None,
                     "risk": risk, "required_approvals": [deepcopy(approval)],
                     "changes": [{"path": "/spec", "before": deepcopy(before.get("spec")), "after": None}]}
        operations.append(operation)
        if approved:
            approvals.append(deepcopy(approval))
        else:
            blocker = deepcopy(operation); blocker["action"] = "blocked"; blocker["reason"] = "exact approval tuple is absent"; blockers.append(blocker)
    plan = {
        "schema": PLAN_SCHEMA,
        "version": VERSION,
        "document_kind": "pcbdoc",
        "desired_root": desired_manifest["content_hash"],
        "observed_root": observed_manifest["content_hash"],
        "native_sha256": observed_manifest["native"]["sha256"],
        "policy_hash": desired_manifest["policy_hash"],
        "provider_fingerprint": observed_manifest["native"]["provider_fingerprint"],
        "migration_registry_fingerprint": migration_fingerprint,
        "operations": operations,
        "blockers": blockers,
        "approvals": approvals,
        "summary": {
            "operation_count": len(operations),
            "change_count": sum(len(row["changes"]) for row in operations),
            "blocker_count": len(blockers),
            "approval_count": len(approvals),
            "affected_addresses": sorted(row["address"] for row in operations),
        },
    }
    # Stable codes of coded blockers (e.g. PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE), so a compact reply names the cause;
    # absent when no blocker has one, so every existing plan keeps its hash.
    codes = sorted({row["code"] for row in blockers if "code" in row})
    if codes:
        plan["summary"]["blocker_codes"] = codes
    # STACK-APPLY8: warnings (LAYER_REMOVE_DROPS_PLANE_CONNECTIONS) only when there are any, so plans keep their hashes.
    if warnings:
        plan["warnings"] = warnings
        plan["summary"]["warning_codes"] = sorted({row["code"] for row in warnings})
    if state is not None:
        plan["state"] = {"serial": state["serial"], "hash": project_state.state_hash(state),
                         "state_backed": sorted(project_state.STATE_BACKED), "imported_in_memory": imported_addresses,
                         "import_required": bool(imported_addresses) and not import_state}
    plan["content_hash"] = qualified_hash(plan)
    return plan


DRAG_TOLERANCE_NM = 50_000  # DesignChurnCore.DragToleranceNm
PAD_TOLERANCE_NM = 10_000  # DesignChurnCore.PadToleranceNm
_DRAG_GEOMETRY_FIELDS = ("id", "union_id", "start_nm", "end_nm", "at_nm", "center_nm", "radius_nm",
                         "start_angle_udeg", "end_angle_udeg")
_FULL_TURN_UDEG = 360_000_000


def _geometry_key(segment: dict[str, Any], drop: tuple[str, ...] = ("id", "union_id")) -> str:
    return json.dumps({k: v for k, v in segment.items() if k not in drop}, sort_keys=True, separators=(",", ":"))


def _point(value: Any) -> tuple[int, int] | None:
    return (value[0], value[1]) if isinstance(value, list) and len(value) == 2 else None


def _distance(p, q) -> float:
    return math.sqrt((p[0] - q[0]) ** 2 + (p[1] - q[1]) ** 2)


def _endpoints(segment: dict[str, Any]) -> list[tuple[float, float]]:
    """DesignChurnCore.Endpoints: start/end/at points, then arc ends from centre, radius and angles."""
    ends = [p for p in (_point(segment.get(n)) for n in ("start_nm", "end_nm", "at_nm")) if p is not None]
    centre = _point(segment.get("center_nm"))
    if centre is not None and isinstance(segment.get("radius_nm"), int):
        for name in ("start_angle_udeg", "end_angle_udeg"):
            if isinstance(segment.get(name), int):
                angle = segment[name] / 1_000_000 * math.pi / 180
                ends.append((centre[0] + segment["radius_nm"] * math.cos(angle),
                             centre[1] + segment["radius_nm"] * math.sin(angle)))
    return ends


def _segment_deviation(a: dict[str, Any], b: dict[str, Any]) -> float | None:
    """DesignChurnCore.Deviation: tracks = worse end (either direction); arcs = worst of centre, radius and ends;
    a segment with at_nm (via) = centre distance; None for other kinds or missing fields."""
    def pair(p, q) -> float:
        return min(max(_distance(p[0], q[0]), _distance(p[1], q[1])), max(_distance(p[0], q[1]), _distance(p[1], q[0])))
    kind = a.get("kind")
    if kind != b.get("kind"):
        return None
    ends_a, ends_b = _endpoints(a), _endpoints(b)
    if isinstance(a.get("at_nm"), list) and isinstance(b.get("at_nm"), list) and len(ends_a) == 1 and len(ends_b) == 1:
        return _distance(ends_a[0], ends_b[0])
    if kind == "track" and len(ends_a) == 2 and len(ends_b) == 2:
        return pair(ends_a, ends_b)
    ca, cb = _point(a.get("center_nm")), _point(b.get("center_nm"))
    if kind == "arc" and ca is not None and cb is not None and len(ends_a) == 2 and len(ends_b) == 2 \
            and isinstance(a.get("radius_nm"), int) and isinstance(b.get("radius_nm"), int):
        return max(_distance(ca, cb), abs(a["radius_nm"] - b["radius_nm"]), pair(ends_a, ends_b))
    return None


def _arc_sweep(segment: dict[str, Any]) -> int | None:
    start, end = segment.get("start_angle_udeg"), segment.get("end_angle_udeg")
    if not isinstance(start, int) or not isinstance(end, int):
        return None
    return (end - start) % _FULL_TURN_UDEG or _FULL_TURN_UDEG


def _length(segment: dict[str, Any]) -> float:
    """DesignChurnCore.Length: track length, arc length, 0 for vias and other kinds."""
    s, e = _point(segment.get("start_nm")), _point(segment.get("end_nm"))
    if segment.get("kind") == "track" and s is not None and e is not None:
        return _distance(s, e)
    if segment.get("kind") == "arc" and isinstance(segment.get("radius_nm"), int) and _arc_sweep(segment) is not None:
        sweep = (segment["end_angle_udeg"] - segment["start_angle_udeg"]) % _FULL_TURN_UDEG
        return segment["radius_nm"] * (2 * math.pi if sweep == 0 else sweep / 1_000_000 * math.pi / 180)
    return 0.0


def _samples(segment: dict[str, Any]) -> list[tuple[float, float]] | None:
    """DesignChurnCore.Samples: points at most 10 um apart (ends included); a via is its centre."""
    step = 10_000
    kind = segment.get("kind")
    at = _point(segment.get("at_nm"))
    if kind == "via" and at is not None:
        return [at]
    s, e = _point(segment.get("start_nm")), _point(segment.get("end_nm"))
    if kind == "track" and s is not None and e is not None:
        count = max(1, math.ceil(_length(segment) / step))
        return [(s[0] + (e[0] - s[0]) * i / count, s[1] + (e[1] - s[1]) * i / count) for i in range(count + 1)]
    c, sweep = _point(segment.get("center_nm")), _arc_sweep(segment)
    if kind == "arc" and c is not None and isinstance(segment.get("radius_nm"), int) and sweep is not None:
        radius, start = segment["radius_nm"], segment["start_angle_udeg"]
        count = max(1, math.ceil(_length(segment) / step))
        angles = ((start + sweep * i / count) / 1_000_000 * math.pi / 180 for i in range(count + 1))
        return [(c[0] + radius * math.cos(a), c[1] + radius * math.sin(a)) for a in angles]
    return None


def _distance_to(p, segment: dict[str, Any]) -> float:
    """DesignChurnCore.DistanceTo: exact distance from a point to a track, arc or via centre."""
    kind = segment.get("kind")
    s, e = _point(segment.get("start_nm")), _point(segment.get("end_nm"))
    if kind == "track" and s is not None and e is not None:
        dx, dy = e[0] - s[0], e[1] - s[1]
        length2 = dx * dx + dy * dy
        t = 0 if length2 == 0 else min(1, max(0, ((p[0] - s[0]) * dx + (p[1] - s[1]) * dy) / length2))
        return math.sqrt((p[0] - s[0] - t * dx) ** 2 + (p[1] - s[1] - t * dy) ** 2)
    c, sweep = _point(segment.get("center_nm")), _arc_sweep(segment)
    if kind == "arc" and c is not None and isinstance(segment.get("radius_nm"), int) and sweep is not None:
        angle = math.atan2(p[1] - c[1], p[0] - c[0]) * 180 / math.pi * 1_000_000
        offset = math.fmod(math.fmod(angle - segment["start_angle_udeg"], _FULL_TURN_UDEG) + _FULL_TURN_UDEG,
                           _FULL_TURN_UDEG)
        if offset <= sweep:
            return abs(_distance(p, c) - segment["radius_nm"])
        return min(_distance(p, q) for q in _endpoints(segment))
    at = _point(segment.get("at_nm"))
    return _distance(p, at) if at is not None else float("inf")


def _ordered(line):
    return line if line[0] <= line[1] else (line[1], line[0])


def _join(first, second):
    """DesignChurnCore.Join: the joined line of two tracks sharing an end on one line, else None."""
    for shared, far_first in ((first[0], first[1]), (first[1], first[0])):
        for other, far_second in ((second[0], second[1]), (second[1], second[0])):
            if shared != other or far_first == far_second:
                continue
            ux, uy = far_first[0] - shared[0], far_first[1] - shared[1]
            vx, vy = far_second[0] - shared[0], far_second[1] - shared[1]
            if ux * vx + uy * vy >= 0:
                return None
            lx, ly = far_second[0] - far_first[0], far_second[1] - far_first[1]
            distance = abs(lx * (shared[1] - far_first[1]) - ly * (shared[0] - far_first[0])) / math.sqrt(lx * lx + ly * ly)
            return (far_first, far_second) if distance <= PAD_TOLERANCE_NM + 0.5 else None
    return None


def _merge_collinear(segments: list[dict[str, Any]]) -> list[tuple[str, dict[str, Any]]]:
    """DesignChurnCore.MergeCollinear: per attribute set, tracks sharing an end on one line merge far end to far end;
    track ends canonical; arcs, vias and other segments pass unchanged; deterministic (key order)."""
    result: list[tuple[str, dict[str, Any]]] = []
    groups: dict[str, tuple[dict[str, Any], list]] = {}
    for segment in segments:
        start, end = _point(segment.get("start_nm")), _point(segment.get("end_nm"))
        if segment.get("kind") != "track" or start is None or end is None or start == end:
            result.append((_geometry_key(segment), segment))
            continue
        template = {k: v for k, v in segment.items() if k not in ("id", "union_id", "start_nm", "end_nm")}
        groups.setdefault(_geometry_key(template), (template, []))[1].append((start, end))
    for attributes in sorted(groups):
        template, lines = groups[attributes]
        lines.sort(key=_ordered)
        joined = True
        while joined:
            joined = False
            for i in range(len(lines)):
                for j in range(i + 1, len(lines)):
                    line = _join(lines[i], lines[j])
                    if line is not None:
                        lines[i] = line
                        del lines[j]
                        joined = True
                        break
                if joined:
                    break
        for line in lines:
            a, b = _ordered(line)
            segment = {**template, "start_nm": [a[0], a[1]], "end_nm": [b[0], b[1]]}
            result.append((_geometry_key(segment), segment))
    return result


def _subtract(left: list[tuple[str, dict[str, Any]]], right: list[tuple[str, dict[str, Any]]]) -> list[dict[str, Any]]:
    counts: dict[str, int] = {}
    for key, _ in right:
        counts[key] = counts.get(key, 0) + 1
    result = []
    for key, segment in left:
        if counts.get(key, 0) > 0:
            counts[key] -= 1
        else:
            result.append(segment)
    return result


def _drag_deviation(removed: list[dict[str, Any]], added: list[dict[str, Any]]) -> int | None:
    """DesignChurnCore.DragDeviation: one-to-one matching within DRAG_TOLERANCE_NM, closest first."""
    if len(removed) != len(added):
        return None
    pool = [(_geometry_key(s, _DRAG_GEOMETRY_FIELDS), s) for s in added]
    worst = 0.0
    for segment in sorted(removed, key=_geometry_key):
        attributes = _geometry_key(segment, _DRAG_GEOMETRY_FIELDS)
        best, best_deviation = -1, float("inf")
        for index, (other_attributes, other) in enumerate(pool):
            value = _segment_deviation(segment, other) if other_attributes == attributes else None
            if value is not None and value < best_deviation:
                best, best_deviation = index, value
        if best < 0 or best_deviation > DRAG_TOLERANCE_NM + 0.5:
            return None
        worst = max(worst, best_deviation)
        pool.pop(best)
    if abs(sum(map(_length, removed)) - sum(map(_length, added))) > DRAG_TOLERANCE_NM + 0.5:
        return None
    return math.ceil(worst - 1e-6)


def _free_ends(segments: list[dict[str, Any]]) -> list[tuple[float, float]]:
    ends = [(index, point) for index, segment in enumerate(segments) if segment.get("kind") in ("track", "arc")
            for point in _endpoints(segment)]
    return [point for index, point in ends
            if not any(other != index and _distance(p, point) <= PAD_TOLERANCE_NM + 0.5 for other, p in ends)]


def _union_deviation(removed: list[dict[str, Any]], added: list[dict[str, Any]]) -> int | None:
    """DesignChurnCore.UnionDeviation (CHURN-4): per attribute group the same copper union (Hausdorff, free ends,
    total length within DRAG_TOLERANCE_NM)."""
    tolerance = DRAG_TOLERANCE_NM + 0.5

    def group(segment: dict[str, Any]) -> str:
        copy = {k: v for k, v in segment.items() if k not in _DRAG_GEOMETRY_FIELDS and k != "kind"}
        return ("via|" if segment.get("kind") == "via" else "path|") + _geometry_key(copy)

    def directed(source, target) -> float:
        return max((min(_distance_to(p, t) for t in target) for s in source for p in _samples(s)), default=0.0)

    def nearest(source, target) -> float:
        if not source:
            return 0.0
        if not target:
            return float("inf")
        return max(min(_distance(p, q) for q in target) for p in source)

    groups = {group(s) for s in removed}
    if groups != {group(s) for s in added}:
        return None
    worst = 0.0
    for name in sorted(groups):
        a = [s for s in removed if group(s) == name]
        b = [s for s in added if group(s) == name]
        if any(_samples(s) is None for s in a + b):
            return None
        hausdorff = max(directed(a, b), directed(b, a))
        if hausdorff > tolerance:
            return None
        free_a, free_b = _free_ends(a), _free_ends(b)
        ends = max(nearest(free_a, free_b), nearest(free_b, free_a))
        if ends > tolerance:
            return None
        if abs(sum(map(_length, a)) - sum(map(_length, b))) > tolerance:
            return None
        worst = max(worst, hausdorff, ends)
    return math.ceil(worst - 1e-6)


def _route_delta_deviation(remove: list[Any], add: list[Any]) -> int | None:
    """Twin of DesignChurnCore.RouteDeltaDeviation: collinear re-splits merged, then the one-to-one drag matching,
    then the n:m union form (CHURN-4); 0 when the merged sides are equal; None beyond DRAG_TOLERANCE_NM."""
    merged_old = _merge_collinear([s for s in remove if isinstance(s, dict)])
    merged_now = _merge_collinear([s for s in add if isinstance(s, dict)])
    removed = _subtract(merged_old, merged_now)
    added = _subtract(merged_now, merged_old)
    if not removed and not added:
        return 0
    drag = _drag_deviation(removed, added)
    return drag if drag is not None else _union_deviation(removed, added)


def converged_after_create(first_plan: dict[str, Any], second_plan: dict[str, Any]) -> bool:
    """Whether an apply's second plan (after save/reopen/re-export) proves convergence.

    Empty converges. Otherwise only when every operation is the ADOPT_NOT_STORABLE adopt (single change
    /ownership observe->managed) of a resource the first plan created or updated (CONVOWN1): that family has no
    native field for the ownership key, so its re-export is always observe. Any other change, operation, blocker or address fails.
    H256: a route update (with route_delta) of an address the first plan updated also converges when its members are
    the same copper within DRAG_TOLERANCE_NM: collinear re-splits merged, one-to-one drag or the n:m union form
    (_route_delta_deviation). The second plan is built without the approval ledger (it binds the pre-mutation root),
    so such a route update may carry exactly its own "exact approval tuple is absent" blocker (the operation's clone,
    ROUTEW2); no other blocker for it. Twin of DesignPlanCore.ConvergedAfterCreate.
    """
    operations = second_plan.get("operations") or []
    blockers = second_plan.get("blockers") or []
    if not operations:
        return not blockers
    # CONVOWN1: an update writes ownership managed like a create, so its non-storable re-export is observe too.
    created = {op.get("address") for op in first_plan.get("operations") or []
               if isinstance(op, dict) and op.get("action") in ("create", "update")}
    routed = {op.get("address") for op in first_plan.get("operations") or []
              if isinstance(op, dict) and op.get("action") == "update" and isinstance(op.get("route_delta"), dict)}
    pending: set[str] = set()
    drifted_routes: dict[str, dict[str, Any]] = {}
    for op in operations:
        delta = op.get("route_delta") if isinstance(op, dict) else None
        if isinstance(op, dict) and op.get("action") == "update" and isinstance(op.get("address"), str) \
                and op["address"] in routed and isinstance(delta, dict) \
                and isinstance(delta.get("remove_members"), list) and isinstance(delta.get("add_members"), list):
            if op["address"] in drifted_routes \
                    or _route_delta_deviation(delta["remove_members"], delta["add_members"]) is None:
                return False
            drifted_routes[op["address"]] = op
            continue
        if not isinstance(op, dict) or op.get("action") != "adopt":
            return False
        address = op.get("address")
        if not isinstance(address, str) or address not in created or address in pending:
            return False
        if op.get("changes") != [{"path": "/ownership", "before": "observe", "after": "managed"}]:
            return False
        pending.add(address)
    # Every blocker is consumed once: a converged route drift's own approval blocker or a pending adopt's
    # ADOPT_NOT_STORABLE blocker; every pending adopt needs its blocker.
    for blocker in blockers:
        if not isinstance(blocker, dict) or "code" in blocker:
            return False
        drifted_route = drifted_routes.pop(blocker.get("address"), None) if isinstance(blocker.get("address"), str) else None
        if drifted_route is not None:
            if not _is_own_approval_absent_blocker(blocker, drifted_route):
                return False
            continue
        reason = blocker.get("reason")
        if blocker.get("address") not in pending or not isinstance(reason, str) \
                or not reason.startswith("ADOPT_NOT_STORABLE:"):
            return False
        pending.discard(blocker["address"])
    return not pending


def _is_own_approval_absent_blocker(blocker: dict[str, Any], operation: dict[str, Any]) -> bool:
    """ROUTEW2: the blocker is the unapproved clone of exactly this operation (action "blocked" plus the
    "exact approval tuple is absent" reason, nothing else differs). Twin of DesignPlanCore.IsOwnApprovalAbsentBlocker."""
    if blocker.get("action") != "blocked" or blocker.get("reason") != "exact approval tuple is absent":
        return False
    clone = {key: value for key, value in blocker.items() if key != "reason"}
    clone["action"] = operation.get("action")
    return clone == operation


def approval_request(plan: dict[str, Any]) -> dict[str, Any]:
    if plan.get("schema") != PLAN_SCHEMA or plan.get("version") != VERSION or plan.get("content_hash") != qualified_hash(plan):
        raise ValueError("invalid design plan")
    rows: dict[str, dict[str, Any]] = {}
    for operation in plan.get("operations", []):
        for approval in operation.get("required_approvals", []):
            rows.setdefault(_approval_key(approval), deepcopy(approval))
    result = {
        "schema": APPROVAL_REQUEST_SCHEMA,
        "version": VERSION,
        "request_plan_hash": plan["content_hash"],
        "approval_count": len(rows),
        "approvals": [rows[key] for key in sorted(rows)],
    }
    result["content_hash"] = qualified_hash(result)
    return result


def approval_ledger(request: dict[str, Any], approved_by: str) -> dict[str, Any]:
    if request.get("schema") != APPROVAL_REQUEST_SCHEMA or request.get("version") != VERSION:
        raise ValueError("unsupported design approval request")
    if request.get("content_hash") != qualified_hash(request):
        raise ValueError("design approval request content_hash mismatch")
    if not approved_by.strip():
        raise ValueError("approved_by must not be empty")
    result = {"schema": APPROVAL_LEDGER_SCHEMA, "version": VERSION, "request_hash": request["content_hash"],
              "request_plan_hash": request["request_plan_hash"], "approved_by": approved_by,
              "approvals": deepcopy(request["approvals"])}
    result["content_hash"] = qualified_hash(result)
    return result


def _manifest(root: Path) -> dict[str, Any]:
    verify_bundle(root / "manifest.json", root)
    return json.loads((root / "manifest.json").read_bytes())


def _read_root(root: Path, name: str) -> dict[str, Any]:
    manifest = _manifest(root)
    digest = manifest["roots"][name]["hash"].removeprefix("sha256:")
    return json.loads((root / "objects" / "sha256" / digest[:2] / digest[2:]).read_bytes())


def _require_loss_complete(root: Path, label: str) -> None:
    loss = _read_root(root, "loss")
    if loss.get("complete") is not True or loss.get("blockers"):
        raise ValueError(f"the {label} PcbDoc bundle has a nonempty loss report and is observe-only")


def _index(collections: dict[str, list[dict[str, Any]]]) -> dict[str, dict[str, Any]]:
    result: dict[str, dict[str, Any]] = {}
    for resource in (row for rows in collections.values() for row in rows):
        if resource["address"] in result:
            raise ValueError(f"duplicate design resource address: {resource['address']}")
        result[resource["address"]] = resource
    return result


ACTIVE_LAYER_UNREADABLE = ("Altium reads no per-set active layer back, so it cannot be a desired value; drop "
                           "active_layer_id from the layer-set spec")
LOSS_TANGENT_UNWRITABLE = ("loss_tangent_ppb is not writable through Altium's API (the dielectric keeps its old loss "
                           "tangent); keep the observed value and set it in Altium's Layer Stack Manager")


def _layer_loss_tangents(node: Any) -> dict[int, int]:
    values: dict[int, int] = {}

    def visit(value: Any) -> None:
        if isinstance(value, dict):
            dielectric = value.get("dielectric")
            if isinstance(value.get("layer_id"), int) and isinstance(dielectric, dict) \
                    and isinstance(dielectric.get("loss_tangent_ppb"), int):
                values[value["layer_id"]] = dielectric["loss_tangent_ppb"]
            for child in value.values():
                visit(child)
        elif isinstance(value, list):
            for child in value:
                visit(child)
    visit(node)
    return values


def _sets_unreadable_active_layer(resource: dict[str, Any]) -> bool:
    """A layer-set spec that sets active_layer_id (twin of DesignPlanCore.SetsUnreadableActiveLayer): Altium's
    IPCB_BoardLayerSet exposes no per-set active layer read, so the value could never converge on re-plan; blocked at
    plan time instead of the host's apply-time refusal (PCB_LAYER_SET_ACTIVE_LAYER_UNREADABLE, rolled back)."""
    return resource.get("resource_type") == "layer-set" and "active_layer_id" in (resource.get("spec") or {})


def layer_in_use_reason(name: str, layer_id: int, users: list[str]) -> str:
    """The LAYER_IN_USE wording, shared with the apply-time refusal (StackupTopologyPlan.InUseMessage) and the C# twin."""
    return f"Layer {name} (layer_id {layer_id}) is used by {len(users)} native object(s): {', '.join(users)}; delete or move them first."


def _removed_layer_in_use(before: dict[str, Any] | None, after: dict[str, Any]) -> str | None:
    """A layer-stack plan that removes a layer the pull saw native objects on (altium.properties.layer_users, H215)
    is blocked at plan time (twin of DesignPlanCore.RemovedLayerInUse); apply re-checks the live board and refuses the
    same way."""
    if before is None or after.get("resource_type") != "layer-stack":
        return None
    users = ((before.get("altium") or {}).get("properties") or {}).get("layer_users") or {}
    kept = {row.get("layer_id") for row in (after.get("spec") or {}).get("layers") or []}
    for row in (before.get("spec") or {}).get("layers") or []:
        found = users.get(str(row.get("layer_id"))) or []
        if row.get("layer_id") not in kept and found:
            return layer_in_use_reason(row.get("name", ""), row["layer_id"], sorted(found))
    return None


def plane_removal_unsupported_message(name: str, layer_id: int) -> str:
    """The LAYER_REMOVE_PLANE_UNSUPPORTED wording, shared with the apply-time refusal
    (StackupTopologyPlan.PlaneUnsupportedMessage) and the C# twin (DesignPlanCore)."""
    return (f"Removing internal plane layer {name} (layer_id {layer_id}) is not supported through the API: Altium "
            "restores the plane on save + reopen; remove the layer in Altium's Layer Stack Manager.")


def _removed_plane(before: dict[str, Any] | None, after: dict[str, Any]) -> str | None:
    """STACK-REFUSE1 (ruling main 14:46): a layer-stack plan that removes an internal-plane layer is blocked (twin of
    DesignPlanCore.RemovedPlane); neither V7 RemoveFromStack nor a master-stack RemoveLayer survived save + reopen
    live (apC9, apC10), so apply refuses the same way (StackupTopologyPlan.Plan)."""
    if before is None or after.get("resource_type") != "layer-stack":
        return None
    kept = {row.get("layer_id") for row in (after.get("spec") or {}).get("layers") or []}
    for row in (before.get("spec") or {}).get("layers") or []:
        if row.get("layer_id") not in kept and row.get("role") == "internal-plane":
            return plane_removal_unsupported_message(row.get("name", ""), row["layer_id"])
    return None


def drops_plane_connections_message(name: str, layer_id: int, nets: list[dict[str, Any]]) -> str:
    """The LAYER_REMOVE_DROPS_PLANE_CONNECTIONS wording, shared with the C# twin (DesignPlanCore, StackupTopologyPlan)."""
    rows = ", ".join(f"{row['net']} ({row['vias']} via(s), {row['pads']} pad(s))" for row in nets)
    return f"Removing layer {name} (layer_id {layer_id}) drops the plane connection of {len(nets)} net(s): {rows}."


def _layer_removals(address: str, before: dict[str, Any] | None, after: dict[str, Any], operation: dict[str, Any],
                    warnings: list[dict[str, Any]]) -> None:
    """STACK-APPLY8 (ruling main 14:01, twin of DesignPlanCore.LayerRemovals): a layer-stack operation that removes a
    plane the pull saw split planes on (altium.properties.layer_removal) lists them (layer_removals: count + nets; apply
    deletes them with the layer); nets whose vias/pads lose their plane connection become a
    LAYER_REMOVE_DROPS_PLANE_CONNECTIONS warning, not a blocker."""
    if before is None or after.get("resource_type") != "layer-stack":
        return
    evidence = ((before.get("altium") or {}).get("properties") or {}).get("layer_removal")
    if not isinstance(evidence, dict):
        return
    kept = {row.get("layer_id") for row in (after.get("spec") or {}).get("layers") or []}
    removals = []
    for row in (before.get("spec") or {}).get("layers") or []:
        layer_id = row.get("layer_id") or 0
        removal = evidence.get(str(layer_id))
        if layer_id in kept or not isinstance(removal, dict):
            continue
        name = row.get("name", "")
        nets = sorted(plane.get("net") or "" for plane in removal.get("split_planes") or [])
        removals.append({"layer_id": layer_id, "name": name, "split_plane_count": len(nets), "split_plane_nets": nets})
        connections = sorted(({"net": value.get("net") or "", "vias": value.get("vias") or 0, "pads": value.get("pads") or 0}
                              for value in removal.get("plane_connections") or []), key=lambda value: value["net"])
        connections = [value for value in connections if value["vias"] + value["pads"] > 0]
        if connections:
            warnings.append({"code": "LAYER_REMOVE_DROPS_PLANE_CONNECTIONS", "address": address, "layer_id": layer_id,
                             "name": name, "nets": connections,
                             "message": drops_plane_connections_message(name, layer_id, connections)})
    if removals:
        operation["layer_removals"] = removals


def _unwritable_change(resource_type: str, changes: list[dict[str, Any]]) -> str | None:
    """A change no native setter can make (twin of DesignPlanCore.UnwritableChange): Altium 26.12 keeps a dielectric's
    loss tangent after IPCB_DielectricLayer.SetState_DielectricLossTangent, so a desired loss_tangent_ppb that differs
    from the observed one (0 for a new layer) never converges."""
    if resource_type != "layer-stack":
        return None
    for change in changes:
        if change["path"].endswith("/loss_tangent_ppb"):
            return LOSS_TANGENT_UNWRITABLE
        before = _layer_loss_tangents(change.get("before"))
        if any(value != before.get(layer, 0) for layer, value in _layer_loss_tangents(change.get("after")).items()):
            return LOSS_TANGENT_UNWRITABLE
    return None


# Families whose ownership lives on the native object (the etch UnionIndex), so an adopt can be stored.
ADOPTABLE = frozenset({"text", "fill", "region", "keepout", "dimension"})
# Families whose ownership is declared by the desired state and never stored: the pull reads every component, polygon,
# the polygon manager and the layer stack as observe, so "managed" on one only lets the writer change it; with nothing
# else changed it is converged, not an adopt. Its values still compare after save (STACKUP-FIX1, B10).
DECLARED_OWNERSHIP = frozenset({"component", "polygon", "polygon-manager", "layer-stack", "route"})


def _changes(before: dict[str, Any] | None, after: dict[str, Any], board_unit: str | None = None) -> list[dict[str, Any]]:
    if route_writer.is_route(after):
        return route_writer.changes(before, after)
    scope_unit = board_unit if after.get("resource_type") == "rule" else None
    ignored = set(after.get("ignore_changes", []))
    # A keepout's native identity (UnionIndex/UniqueID provenance) is provider-owned: the writer derives it from the
    # address and never reads it, so a difference there is no change (the C# twin DesignPlanCore agrees).
    # The keepout layer is named by /spec/layer_name (compared, so a real layer move is still a change); layer_id and
    # its derived layer_kind are readback only (layer_id is optional, deprecated and never used by the writer), so a
    # desired keepout that omits them or carries a stale number converges.
    if after.get("resource_type") == "keepout":
        ignored.update({"/altium/properties", "/spec/layer_id", "/spec/layer_kind"})
    # A dimension's native identity (UnionIndex/UniqueID provenance) is provider-owned like a keepout's.
    # Free text/fill/region (C04) too; their net is readback only (altium.properties.net_name, never written).
    if after.get("resource_type") in {"dimension", "text", "fill", "region"}:
        ignored.add("/altium/properties")
    # A layer stack's layer_users (H215) is the pull's census of objects on each layer: readback, never written.
    if after.get("resource_type") == "layer-stack":
        ignored.add("/altium/properties/layer_users")
        ignored.add("/altium/properties/layer_removal")
    # A component IR written before primitive_lock existed omits it: the writer keeps the board's primitive lock, so the
    # omitted field is no change (the C# twin DesignPlanCore agrees). /spec/locked is the position lock.
    if after.get("resource_type") == "component" and "primitive_lock" not in (after.get("spec") or {}):
        ignored.add("/spec/primitive_lock")
    changes: list[dict[str, Any]] = []
    _walk("/spec", None if before is None else before.get("spec"), after.get("spec"), ignored, changes, scope_unit)
    _walk("/altium", None if before is None else before.get("altium"), after.get("altium"), ignored, changes)
    return changes


def _walk(path: str, before: Any, after: Any, ignored: set[str], changes: list[dict[str, Any]],
          scope_unit: str | None = None) -> None:
    if any(path == value or path.startswith(value + "/") for value in ignored):
        return
    if (before == after or _same_native_length(path, before, after) or _same_layer_name(path, before, after)
            or _same_rule_scope(path, before, after, scope_unit)):
        return
    if isinstance(before, dict) and isinstance(after, dict):
        for key in sorted(set(before) | set(after)):
            _walk(path + "/" + key.replace("~", "~0").replace("/", "~1"), before.get(key), after.get(key), ignored, changes,
                  scope_unit)
        return
    if isinstance(before, list) and isinstance(after, list) and len(before) == len(after):
        for index, (left, right) in enumerate(zip(before, after)):
            _walk(path + f"/{index}", left, right, ignored, changes, scope_unit)
        return
    changes.append({"path": path, "before": deepcopy(before), "after": deepcopy(after)})


def _layer_name_key(layer: str) -> str:
    return layer.replace(" ", "").replace("-", "").lower()


# A layer is named in desired state (keepout and polygon layer_name). Altium spells it its own way on readback
# ("Keep-Out Layer", "Multi-Layer"); a desired "Keep Out Layer" or "Multi Layer" names the same layer: spaces and '-'
# ignored, case-insensitive, '_' significant (the C# twin DesignPlanCore.SameLayerName / PcbLayerNames agrees).
def _same_layer_name(path: str, before: Any, after: Any) -> bool:
    return (path.endswith("/layer_name") and isinstance(before, str) and isinstance(after, str)
            and _layer_name_key(before) == _layer_name_key(after))


# Altium stores lengths in 1e-7 inch units (2.54 nm). A millimetre value off that grid reads back as the nearest unit,
# e.g. 37.5 mm as 37500001 nm. Two nanometre lengths within half a unit (1.27 nm, so 1 nm for integers) are the same
# native length and are no change; a desired file does not have to be snapped to the readback value to converge.
HALF_NATIVE_UNIT_NM = 1

# B17FIX2/B17FIX3: a rule scope is stored as bare mil (Altium's query unit on any board, B21), desired state carries
# unit-suffixed lengths (H169/H170). Both sides normalized to canonical mil coordinates (bare = already mil) and equal
# are no change (the C# twin DesignPlanCore.SameRuleScope / PcbRuleScopeCore.Normalize(bareIsMil: true) agrees).
_SCOPE_UNIT_NM = {"mm": 1_000_000, "mil": 25_400, "um": 1_000, "in": 25_400_000}


def _same_rule_scope(path: str, before: Any, after: Any, board_unit: str | None) -> bool:
    if board_unit is None or path not in ("/spec/scope1", "/spec/scope2"):
        return False
    if not isinstance(before, str) or not isinstance(after, str):
        return False
    stored, desired = _normalize_rule_scope(before, board_unit), _normalize_rule_scope(after, board_unit)
    return stored is not None and desired is not None and stored == desired


def _scope_decimal(value: int, places: int) -> str:
    text = str(abs(value)).rjust(places + 1, "0")
    return ("-" if value < 0 else "") + (text[:-places] + "." + text[-places:]).rstrip("0").rstrip(".")


def _normalize_rule_scope(scope: str, board_unit: str) -> str | None:
    """The stored (bare mil) form of ``scope``; None when it does not normalize (unknown unit, sub-nm length, range).

    Twin of PcbRuleScopeCore.Normalize(scope, boardUnit, bareIsMil: true).Stored: quoted text and identifiers are kept,
    bare numbers are already mil and written canonically (nearest 0.0001 mil), suffixed lengths become bare mil via
    etch_lengths.format_for_altium (Altium's 0.0001 mil coordinate, ties away from zero). ``board_unit`` (mm or mil)
    is only checked. With bare numbers allowed the region tracking cannot fail, so it is not needed here."""
    if board_unit not in ("mm", "mil"):
        return None
    out: list[str] = []
    index, size = 0, len(scope)
    while index < size:
        char = scope[index]
        if char in "'\"":
            end = index + 1
            while end < size:
                if scope[end] == char:
                    if end + 1 < size and scope[end + 1] == char:
                        end += 2
                        continue
                    break
                end += 1
            end = min(end + 1, size)
            out.append(scope[index:end])
            index = end
            continue
        if char.isalpha() or char == "_":
            end = index + 1
            while end < size and (scope[end].isalnum() or scope[end] == "_"):
                end += 1
            out.append(scope[index:end])
            index = end
            continue
        if char.isdecimal() or (char == "." and index + 1 < size and scope[index + 1].isdecimal()):
            end = index
            while end < size and scope[end].isdecimal():
                end += 1
            if end < size and scope[end] == ".":
                end += 1
                while end < size and scope[end].isdecimal():
                    end += 1
            number = scope[index:end]
            suffix_end = end
            while suffix_end < size and (scope[suffix_end].isalnum() or scope[suffix_end] == "_"):
                suffix_end += 1
            suffix = scope[end:suffix_end]
            if not suffix:
                whole, _, frac = number.partition(".")
                out.append(_scope_decimal(_round_div(int((whole + frac) or "0") * 10_000, 10 ** len(frac)), 4))
            else:
                factor = _SCOPE_UNIT_NM.get(suffix.lower())
                if factor is None:
                    return None
                whole, _, frac = number.partition(".")
                if suffix.lower() == "mil" and len(frac) <= 4:
                    # B24: at most 4 decimals of mil is an exact Altium coordinate (1/10000 mil), never refused.
                    coord = int((whole + frac) or "0") * 10 ** (4 - len(frac))
                    if coord * 254 > etch_lengths.MAX_NM * 100:
                        return None
                    out.append(_scope_decimal(coord, 4))
                    index = suffix_end
                    continue
                numerator = int((whole + frac) or "0") * factor
                denominator = 10 ** len(frac)
                if numerator % denominator:
                    return None
                try:
                    coord = etch_lengths.format_for_altium(numerator // denominator, "mil").coord
                except etch_lengths.LengthError:
                    return None
                out.append(_scope_decimal(coord, 4))
            index = suffix_end
            continue
        out.append(char)
        index += 1
    return "".join(out)


def _same_native_length(path: str, before: Any, after: Any) -> bool:
    if not any(segment.endswith("_nm") for segment in path.split("/")):
        return False
    numbers = [value for value in (before, after) if isinstance(value, int) and not isinstance(value, bool)]
    return len(numbers) == 2 and abs(numbers[0] - numbers[1]) <= HALF_NATIVE_UNIT_NM


def _approval(address: str, risk: str, before_hash: str | None, after_hash: str | None) -> dict[str, Any]:
    result = {"address": address, "risk": risk, "before_hash": before_hash, "after_hash": after_hash}
    result["tuple_hash"] = qualified_hash(result)
    return result


def _require_tuple(value: dict[str, Any]) -> bool:
    copy = {key: item for key, item in value.items() if key != "tuple_hash"}
    if value.get("tuple_hash") != qualified_hash(copy):
        raise ValueError("approval tuple hash mismatch")
    return True


def _approval_key(value: dict[str, Any]) -> str:
    return "\n".join((value["address"], value["risk"], value.get("before_hash") or "", value.get("after_hash") or "", value["tuple_hash"]))


def _risk(resource_type: str) -> str:
    if resource_type in {"layer-stack", "via-profile", "impedance-profile"}:
        return "top"
    if resource_type in {"route", "rule", "class", "differential-pair", "from-to", "xsignal", "polygon", "polygon-manager", "keepout", "fill", "region"}:
        return "electrical-risk"
    if resource_type == "room":
        return "layout-risk"
    if resource_type in {"document", "grid", "guide", "layer-set", "dimension", "text"}:
        return "low-risk"
    return "observe"


def _is_promoted(resource: dict[str, Any], resource_type: str) -> bool:
    if resource_type not in PROMOTED:
        return False
    spec = resource.get("spec", {})
    if resource_type == "rule":
        return spec.get("rule_kind") in PROMOTED_RULE_KINDS
    if resource_type == "class":
        return not spec.get("generated", False) and spec.get("class_kind") in {
            "net", "component", "differential-pair", "from-to", "xsignal",
        }
    return True


def _require_hash(value: str, label: str) -> None:
    if len(value) != 71 or not value.startswith("sha256:") or any(char not in "0123456789abcdef" for char in value[7:]):
        raise ValueError(f"invalid {label}")
