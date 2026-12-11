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
        net = "pcb/net/" + address.removeprefix("pcb/route/")
        if net not in nets:
            unrelated.append(address)
            continue
        row = deepcopy(target)
        row["ownership"] = "managed"
        carried.append(row)
    if unrelated:
        raise RouteWriteError("ROUTE_CHANGE_UNRELATED", "route changed on a net no moved pad touches: " + ", ".join(unrelated))
    return carried


def carry(desired: dict[str, Any], routes: Iterable[dict[str, Any]]) -> dict[str, Any]:
    """Put carried route resources into a desired bundle input (collections.routes), replacing same addresses."""
    out = deepcopy(desired)
    rows = {r["address"]: r for r in out.setdefault("collections", {}).get("routes", [])}
    for route in routes:
        rows[route["address"]] = deepcopy(route)
    out["collections"]["routes"] = [rows[a] for a in sorted(rows)]
    return out
