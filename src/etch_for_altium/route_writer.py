"""H256 route writer, offline half: pcb/route/* resources become writable change-set members.

A part move carries its dependent copper as operations of the SAME board-state change set ("routing reopens
placement"). The dependent copper is never guessed: it is the route diff between a pull before the move and the
post-move pull, restricted to the pad nets of the moved parts. A changed route on any other net is refused
(ROUTE_CHANGE_UNRELATED), it is board churn, not dependent copper.

Op shape (shared with the C# twin DesignPlanCore.RouteDelta): a managed route resource plans as one operation with
``route_delta = {remove_members, add_members, modified}``; members are canonical segments (every field except the
provider-owned ``id`` and ``altium``), ``modified`` names the ids whose geometry changed (reporting only).
The native writer (DesignPcbStateActions.ApplyRoutes) removes the board primitives a removed member covers and
creates the added members through the copper write path (PcbCopperApplyActions.Covers + RoomActions.CreateGeometry),
inside the board-state transaction, so the journal backup rolls the move and its copper back together.
"""
from __future__ import annotations

import json
from collections import Counter
from copy import deepcopy
from typing import Any, Iterable

ROUTE_SCHEMA = "org.etch.pcb-route-geometry"
RESOURCE_TYPE = "route"
PROVIDER_FIELDS = ("id", "altium")
KINDS = ("track", "arc", "via")
# Member fields the native writer reads (PcbCopperApplyActions.Covers/Props): schema pcb-route-geometry-2.0.0 plus the
# copper writer's optional via tenting. Every length carries its unit suffix; a key outside this set is refused, so a
# declared-unchanged route is a no-op and nothing unit-less reaches apply (ROUTEW1G).
MEMBER_FIELDS = {"track": ("start_nm", "end_nm", "width_nm"),
                 "arc": ("center_nm", "radius_nm", "start_angle_udeg", "end_angle_udeg", "width_nm"),
                 "via": ("at_nm", "diameter_nm", "hole_diameter_nm", "start_layer", "stop_layer")}
COMMON_FIELDS = ("kind", "layer", "net_address")
OPTIONAL_FIELDS = ("id", "altium", "profile_address", "union_id", "tent_top", "tent_bottom")
POINT_FIELDS = ("start_nm", "end_nm", "center_nm", "at_nm")


class RouteWriteError(ValueError):
    def __init__(self, code: str, message: str):
        super().__init__(f"{code}: {message}")
        self.code = code


def is_route(resource: dict[str, Any] | None) -> bool:
    return bool(resource) and resource.get("schema") == ROUTE_SCHEMA


def resource_type(resource: dict[str, Any]) -> str:
    """The plan family of a resource; a route-geometry resource has no resource_type field and plans as "route"."""
    return RESOURCE_TYPE if is_route(resource) else resource.get("resource_type", "")


def segment_key(segment: dict[str, Any]) -> str:
    if segment.get("kind") not in KINDS:
        raise RouteWriteError("ROUTE_SEGMENT_KIND_INVALID", f"segment kind must be one of {KINDS}: {segment.get('kind')!r}")
    return json.dumps({k: v for k, v in segment.items() if k not in PROVIDER_FIELDS}, sort_keys=True, separators=(",", ":"), ensure_ascii=False)


def net_of(address: str) -> str:
    """The pcb/net/* address a pcb/route/* address carries copper for."""
    return "pcb/net/" + address.removeprefix("pcb/route/")


def member_problem(segment: Any, net_address: str) -> str | None:
    """Why the native writer would refuse this member (None when it can write it): an object of a known kind with
    exactly the per-kind fields, integer *_nm/*_udeg values, [x, y] points, boolean tenting, on ``net_address``."""
    if not isinstance(segment, dict):
        return "a member must be an object"
    kind = segment.get("kind")
    if kind not in KINDS:
        return f"member kind must be one of {KINDS}: {kind!r}"
    required = COMMON_FIELDS + MEMBER_FIELDS[kind]
    if missing := [k for k in required if k not in segment]:
        return f"{kind} member lacks {', '.join(missing)}"
    if unknown := sorted(k for k in segment if k not in required and k not in OPTIONAL_FIELDS):
        return f"{kind} member has unknown fields {', '.join(unknown)} (lengths need the _nm suffix)"
    for key, value in segment.items():
        if key in POINT_FIELDS:
            ok = isinstance(value, list) and len(value) == 2 and all(type(v) is int for v in value)
        elif key.endswith(("_nm", "_udeg")):
            ok = type(value) is int
        elif key in ("tent_top", "tent_bottom"):
            ok = type(value) is bool
        elif key in ("layer", "net_address", "start_layer", "stop_layer", "id"):
            ok = isinstance(value, str)
        elif key in ("profile_address", "union_id"):
            ok = value is None or isinstance(value, str)
        else:
            ok = True
        if not ok:
            return f"{kind} member field {key} has an invalid value {value!r}"
    if segment["net_address"] != net_address:
        return f"member net_address {segment['net_address']!r} is not the route's net {net_address!r}"
    return None


def unwritable(address: str, before: dict[str, Any] | None, after: dict[str, Any],
               nets: set[str] | frozenset[str] = frozenset()) -> tuple[str, str] | None:
    """(code, reason) of a route operation the native writer would refuse, so the plan blocks it (ruling ROUTEW1G:
    plan clean => apply can succeed). ``nets`` are the pcb/net/* addresses of the desired bundle; when it carries
    none the net check is skipped (apply still refuses, ruling ROUTEW1H). Twin of RouteWriterCore.Unwritable."""
    if before is None:
        return "ROUTE_OPERATION_UNSUPPORTED", (f"{address}: a route create is not written (a route applies only as an "
                                               "update of observed copper with its member delta)")
    net = net_of(address)
    delta = route_delta(before, after)
    for member in delta["remove_members"] + delta["add_members"]:
        if (problem := member_problem(member, net)) is not None:
            return "ROUTE_MEMBER_INVALID", f"{address}: {problem}"
    if nets and net not in nets:
        return "ROUTE_MEMBER_NET_UNKNOWN", f"{address}: the route's net {net!r} is no net resource of the desired bundle"
    return None


def _foreign_nets(route: dict[str, Any], nets: set[str]) -> list[str]:
    return sorted({s["net_address"] for s in route.get("segments") or []
                   if isinstance(s, dict) and isinstance(s.get("net_address"), str) and s["net_address"] not in nets})


def route_delta(before: dict[str, Any] | None, after: dict[str, Any] | None) -> dict[str, Any]:
    old = (before or {}).get("segments") or []
    new = (after or {}).get("segments") or []
    have, want = Counter(segment_key(s) for s in old), Counter(segment_key(s) for s in new)
    old_ids = {s.get("id"): segment_key(s) for s in old if s.get("id")}
    new_ids = {s.get("id"): segment_key(s) for s in new if s.get("id")}
    return {"remove_members": [json.loads(k) for k in sorted((have - want).elements())],
            "add_members": [json.loads(k) for k in sorted((want - have).elements())],
            "modified": sorted(i for i in old_ids.keys() & new_ids.keys() if old_ids[i] != new_ids[i])}


def changes(before: dict[str, Any] | None, after: dict[str, Any]) -> list[dict[str, Any]]:
    """Plan changes of a route resource: one /segments row with the member counts (empty when the geometry is equal)."""
    delta = route_delta(before, after)
    if not delta["remove_members"] and not delta["add_members"]:
        return []
    return [{"path": "/segments", "before": len((before or {}).get("segments") or []),
             "after": len(after.get("segments") or []),
             "removed": len(delta["remove_members"]), "added": len(delta["add_members"])}]


def _by_address(routes: Iterable[dict[str, Any]]) -> dict[str, dict[str, Any]]:
    return {r["address"]: r for r in routes if is_route(r)}


def dependent_copper(before_routes: Iterable[dict[str, Any]], after_routes: Iterable[dict[str, Any]],
                     moved_nets: Iterable[str]) -> list[dict[str, Any]]:
    """Desired managed route resources for the moved parts' pad nets, from the pre-move and post-move pulls.

    ``moved_nets`` are pcb/net/* addresses of the moved pads. A route that changed on another net raises
    ROUTE_CHANGE_UNRELATED; a moved-net route that did not change is not carried (no op)."""
    nets = set(moved_nets)
    old, new = _by_address(before_routes), _by_address(after_routes)
    carried, unrelated = [], []
    for address in sorted(old.keys() | new.keys()):
        was, now = old.get(address), new.get(address)
        # A route gone from the post-move pull is all its copper removed: carried as an empty managed route.
        target = now if now is not None else {**deepcopy(was), "segments": []}
        if not changes(was, target):
            continue
        if net_of(address) not in nets or _foreign_nets(target, nets):
            unrelated.append(address)
            continue
        row = deepcopy(target)
        row["ownership"] = "managed"
        carried.append(row)
    if unrelated:
        raise RouteWriteError("ROUTE_CHANGE_UNRELATED", "route changed on a net no moved pad touches: " + ", ".join(unrelated))
    return carried


def declared_copper(observed_routes: Iterable[dict[str, Any]], declared_routes: Iterable[dict[str, Any]],
                    moved_nets: Iterable[str]) -> list[dict[str, Any]]:
    """Desired managed route resources from the copper a placement file declares with its moves (H256/H258: one
    change set, one apply; no churn pull between move and apply).

    Only declared addresses are considered: undeclared copper is left as observed (a place without declared copper
    keeps today's behaviour, any re-cut is reported by churn). A declared row is ``{address: pcb/route/<net>,
    segments: [...]}``; it replaces the observed segments of that route. A net without observed copper is carried as a
    route create, which the plan blocks (ROUTE_OPERATION_UNSUPPORTED; the writer updates observed copper only). A
    declared route that equals the observed one is not carried. A changed route on a net no moved pad touches, or with
    a member on such a net, raises ROUTE_CHANGE_UNRELATED; a malformed row or member (member_problem: missing fields,
    unit-less lengths, another net) raises ROUTE_DECLARED_INVALID."""
    nets = set(moved_nets)
    observed = _by_address(observed_routes)
    carried, unrelated, seen = [], [], set()
    for declared in declared_routes:
        address = declared.get("address") if isinstance(declared, dict) else None
        segments = declared.get("segments") if isinstance(declared, dict) else None
        if not isinstance(address, str) or not address.startswith("pcb/route/") or not isinstance(segments, list) \
                or address in seen:
            raise RouteWriteError("ROUTE_DECLARED_INVALID",
                                  f"declared route needs a unique pcb/route/* address and a segments list: {address!r}")
        seen.add(address)
        for segment in segments:
            if not isinstance(segment, dict):
                raise RouteWriteError("ROUTE_DECLARED_INVALID", f"{address}: segments must be objects")
            segment_key(segment)
        was = observed.get(address)
        target = {**deepcopy(was or {"schema": ROUTE_SCHEMA, "address": address}), "segments": deepcopy(segments)}
        if not changes(was, target):
            continue
        if net_of(address) not in nets or _foreign_nets(target, nets):
            unrelated.append(address)
            continue
        for segment in segments:
            if (problem := member_problem(segment, net_of(address))) is not None:
                raise RouteWriteError("ROUTE_DECLARED_INVALID", f"{address}: {problem}")
        target["ownership"] = "managed"
        carried.append(target)
    if unrelated:
        raise RouteWriteError("ROUTE_CHANGE_UNRELATED", "route changed on a net no moved pad touches: " + ", ".join(sorted(unrelated)))
    return sorted(carried, key=lambda row: row["address"])


def carry(desired: dict[str, Any], routes: Iterable[dict[str, Any]]) -> dict[str, Any]:
    """Put carried route resources into a desired input, replacing same addresses. Accepts a bundle input
    (``{"collections": {"routes": [...]}}``) or board place's flat collections map (``{"routes": [...], ...}``) and
    returns the same form."""
    out = deepcopy(desired)
    target = out.setdefault("collections", {}) if "collections" in out or not out else out
    rows = {r["address"]: r for r in target.get("routes", [])}
    for route in routes:
        rows[route["address"]] = deepcopy(route)
    target["routes"] = [rows[a] for a in sorted(rows)]
    return out
