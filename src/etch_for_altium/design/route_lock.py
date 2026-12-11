"""Route lock file for the route-DSL resolver (ROUTE-DSL1B3, owner H199).

``compile_routes(..., lock=<name>.routes.lock.json)`` stores each solved ``auto()`` leg under a stable key (net,
path ordinal within the net, leg ordinal, target anchor) with its points and an input fingerprint
(``Field.fingerprint``: leg spec + every obstacle in the leg's area + the clearances that judge it). A later compile
reuses a leg whose fingerprint is unchanged and re-solves only the others; ``frozen=True`` refuses with
``ROUTE_LOCK_STALE`` naming the legs instead of re-solving (CI/bench use), ``relock=True`` re-solves every leg.
Reuse is byte-identical to a fresh solve because the resolver is deterministic and the fingerprint covers all it
reads. Canonical JSON (sorted keys, indent 1), lengths with units (H169).
"""
from __future__ import annotations

import json
import os
from pathlib import Path
from typing import Any, Callable

from ..copper_ir import net_resource
from .core import DesignError

LOCK_SCHEMA = "etch.routes.lock"
LOCK_VERSION = 1
_LEG_KEYS = {"net", "layer", "width", "fingerprint", "points"}
_LEG_OPTIONAL = {"shoved_by"}  # ROUTE-DSL1D-B: a displaced leg names its shove head ("<net>#<nth>")


def mm(nm: int) -> str:
    """Exact nm -> ``"<n>mm"`` (no float rounding)."""
    q, r = divmod(abs(int(nm)), 1_000_000)
    s = f"{q}.{r:06d}".rstrip("0").rstrip(".")
    return ("-" if nm < 0 else "") + s + "mm"


def _nm(value: Any, what: str) -> int:
    from .route import length
    try:
        return length(value, what)
    except DesignError as exc:
        raise DesignError("ROUTE_LOCK_INVALID", f"route lock: {what}: {exc}") from None


def anchor_desc(anchor: Any) -> str:
    """A stable, readable name of an ``Anchor`` for leg keys."""
    kind = type(anchor).__name__
    if hasattr(anchor, "name"):
        base = f"{kind} {anchor.name}"
    elif hasattr(anchor, "x"):
        base = f"{kind} {mm(anchor.x)},{mm(anchor.y)}"
    else:
        base = kind
    dx, dy = getattr(anchor, "dx", 0), getattr(anchor, "dy", 0)
    return base + (f" {mm(dx)},{mm(dy)}" if dx or dy else "")


def load_lock(path: str | os.PathLike) -> dict[str, Any]:
    """Read and validate a lock file; ``ROUTE_LOCK_INVALID`` on any schema mismatch."""
    p = Path(path)
    try:
        doc = json.loads(p.read_text(encoding="utf-8"))
    except (OSError, ValueError) as exc:
        raise DesignError("ROUTE_LOCK_INVALID", f"route lock {p.name}: unreadable ({exc}); delete it or relock") from None
    if not isinstance(doc, dict) or doc.get("schema") != LOCK_SCHEMA or doc.get("version") != LOCK_VERSION:
        raise DesignError("ROUTE_LOCK_INVALID", f"route lock {p.name}: expected schema {LOCK_SCHEMA} version "
                          f"{LOCK_VERSION}; relock")
    legs = doc.get("legs")
    if not isinstance(legs, dict):
        raise DesignError("ROUTE_LOCK_INVALID", f"route lock {p.name}: 'legs' must be an object; relock")
    for key, leg in legs.items():
        if not isinstance(leg, dict) or not _LEG_KEYS <= set(leg) <= _LEG_KEYS | _LEG_OPTIONAL \
                or not isinstance(leg["points"], list) or not isinstance(leg.get("shoved_by", ""), str):
            raise DesignError("ROUTE_LOCK_INVALID", f"route lock {p.name}: leg {key!r} needs exactly "
                              f"{sorted(_LEG_KEYS)} (optional {sorted(_LEG_OPTIONAL)}); relock")
        for pt in leg["points"]:
            if not isinstance(pt, list) or len(pt) != 2:
                raise DesignError("ROUTE_LOCK_INVALID", f"route lock {p.name}: leg {key!r} has a bad point; relock")
            _nm(pt[0], f"{key} x"), _nm(pt[1], f"{key} y")
        _nm(leg["width"], f"{key} width")
    return doc


def lock_bytes(doc: dict[str, Any]) -> bytes:
    return json.dumps(doc, sort_keys=True, indent=1, ensure_ascii=False).encode("utf-8") + b"\n"


def write_lock(path: str | os.PathLike, doc: dict[str, Any]) -> bool:
    """Write canonical bytes atomically; False (no write) when the file already holds them."""
    p, data = Path(path), lock_bytes(doc)
    if p.is_file() and p.read_bytes() == data:
        return False
    tmp = p.with_name(p.name + ".tmp")
    tmp.write_bytes(data)
    os.replace(tmp, p)
    return True


class Locker:
    """Per-compile lock state: reuse, re-solve, report, then write (or refuse when frozen)."""

    def __init__(self, path: str | os.PathLike, *, frozen: bool = False, relock: bool = False):
        if frozen and relock:
            raise DesignError("ROUTE_LOCK_MODE", "frozen and relock exclude each other: frozen refuses to re-solve, "
                              "relock re-solves every leg")
        self.path, self.frozen, self.relock = Path(path), frozen, relock
        self.old: dict[str, Any] = load_lock(self.path)["legs"] if self.path.is_file() else {}
        self.new: dict[str, Any] = {}
        self.resolved: list[str] = []
        self.reused: list[str] = []
        self.stale: list[str] = []
        self.changes: list[dict[str, Any]] = []

    def leg(self, key: str, fp: str, solve: Callable[[], list[tuple[int, int]]], *, net: str, layer: str,
            width: int, shoved_by: str | None = None) -> list[tuple[int, int]]:
        """Reuse or solve one leg. ``shoved_by`` marks a leg re-solved around a shove head; its fingerprint holds
        the head's copper, so a changed head (or head area) re-solves it (ROUTE-DSL1D-B)."""
        if key in self.new:
            raise DesignError("ROUTE_LOCK_INVALID", f"route lock: two legs share the key {key!r}")
        old = self.old.get(key)
        old_pts = [(_nm(p[0], key), _nm(p[1], key)) for p in old["points"]] if old else None
        if old and old["fingerprint"] == fp and not self.relock:
            pts = old_pts
            self.reused.append(key)
        else:
            pts = solve()
            self.resolved.append(key)
            if old and old["fingerprint"] != fp:
                self.stale.append(key)
            self.changes.append({"leg": key, "net": net, "layer": layer, "width_nm": width,
                                 "old": [list(p) for p in old_pts] if old_pts else None, "new": [list(p) for p in pts]})
        self.new[key] = {"net": net, "layer": layer, "width": mm(width), "fingerprint": fp,
                         "points": [[mm(x), mm(y)] for x, y in pts]}
        if shoved_by:
            self.new[key]["shoved_by"] = shoved_by
        return pts

    def finish(self) -> dict[str, Any]:
        dropped = sorted(set(self.old) - set(self.new))
        if self.frozen:
            bad = sorted(set(self.resolved) | set(dropped))
            if bad:
                raise DesignError("ROUTE_LOCK_STALE", f"route lock {self.path.name} is stale for {len(bad)} leg(s): "
                                  + "; ".join(bad) + " (frozen: not re-solved; compile without frozen to relock them)",
                                  legs=bad, lock=str(self.path))
        written = write_lock(self.path, {"schema": LOCK_SCHEMA, "version": LOCK_VERSION, "units": "mm",
                                         "legs": self.new})
        return {"path": str(self.path), "written": written, "resolved": self.resolved, "reused": self.reused,
                "stale": self.stale, "dropped": dropped, "changes": self.changes,
                "shoved": {k: v["shoved_by"] for k, v in sorted(self.new.items()) if "shoved_by" in v},
                "counts": {"resolved": len(self.resolved), "reused": len(self.reused), "stale": len(self.stale),
                           "dropped": len(dropped)}}


def lock_change_copper(report: dict[str, Any]) -> tuple[dict[str, Any], dict[str, Any]]:
    """(before, after) copper docs of the re-solved legs (old vs new geometry) for ``copper_preview.diff``
    (VIEW-1B); legs drawn as straight tracks between their points."""
    sides: list[dict[str, list[dict[str, Any]]]] = [{}, {}]
    for ch in report.get("changes", []):
        for side, pts in zip(sides, (ch["old"], ch["new"])):
            segs = side.setdefault(ch["net"], [])
            for p, q in zip(pts or [], (pts or [])[1:]):
                segs.append({"kind": "track", "layer": ch["layer"], "width_nm": ch["width_nm"],
                             "start_nm": list(p), "end_nm": list(q)})
    return tuple({"resources": [net_resource(net, segs) for net, segs in sorted(side.items()) if segs]}
                 for side in sides)  # type: ignore[return-value]


__all__ = ["LOCK_SCHEMA", "LOCK_VERSION", "Locker", "anchor_desc", "load_lock", "lock_bytes", "lock_change_copper",
           "mm", "write_lock"]
