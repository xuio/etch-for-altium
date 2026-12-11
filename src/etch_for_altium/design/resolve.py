"""Walkaround + hugging resolver behind the route DSL (``Path.auto``; owner H198).

One leg at a time on one layer: an A* search on an octilinear grid anchored at the leg's start, so every produced
leg is 0/45/90 degrees, the shortest legal path hugs the obstacles it walks around, and a turn penalty keeps the
corner count low. Obstacles are the pads of other nets, existing copper (the ``copper`` IR and earlier paths in
drawing order), keepouts and the board outline, each inflated by the net-class clearance (the larger of the two
nets' gaps, as in ``etch copper check``) plus half the track width. Distances reuse ``copper_check`` geometry
(cores + radius), so a solved leg passes the offline check by construction.

It never adds vias, picks layers or orders nets (H71): an unsolvable leg is ``ROUTE_UNSOLVABLE`` naming the obstacle
that blocked it most. Deterministic: integer grid, fixed direction order and tuple tie-breaks in the heap.
"""
from __future__ import annotations

import hashlib
import heapq
import json
import math
from typing import Any, Iterable

from .. import copper_check
from .core import DesignError

NM = 1_000_000
SAFETY_NM = 1_000  # rounding headroom over the exact clearance (nm)
DIRS = ((1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0), (-1, -1), (0, -1), (1, -1))  # index * 45 deg, counter-clockwise
TURN = (0.0, 0.4, 1.5)  # penalty in grid steps for a 0 / 45 / 90 degree turn; sharper turns are not taken
CELL = 1 * NM
JOIN_NM = 1000  # copper closer than 1 um joins (ROUTE-DSL1B5 open-net report)
OUTLINE = "board outline"


def _mm(p: tuple[int, int]) -> str:
    return f"({p[0] / NM:g}, {p[1] / NM:g}) mm"


def _rows(block: Any) -> list[dict[str, Any]]:
    cols = (block or {}).get("columns") or []
    return [dict(zip(cols, row)) for row in (block or {}).get("rows") or []]


def _copper_items(copper: Iterable[dict[str, Any]], replaced: Iterable[str] = ()) -> list[dict[str, Any]]:
    """IR docs (``{"resources": [...]}``) or bare resources -> check items (core + radius) per member; the copper of
    a ``replaced`` net (one this run solves again) is skipped, every other net's copper stays (ROUTE-DSL1B5)."""
    out, skip = [], set(replaced)
    for doc in copper:
        for res in (doc.get("resources") if isinstance(doc, dict) and "resources" in doc else [doc]):
            if res["net"] not in skip:
                out += member_items(res["net"], res.get("members") or [])
    return out


def member_key(net: str, m: dict[str, Any]) -> str:
    """The content key of a copper member (ROUTE-FEAS3): net, kind, layer and geometry in mm (3 decimals; a track's
    ends in sorted order). Unlike the label ``NET kind K`` (the member-list index) it survives removals on a copy."""
    f = lambda p: f"{p[0] / NM:.3f},{p[1] / NM:.3f}"  # noqa: E731
    if m["kind"] == "track":
        a, b = sorted((tuple(m["start_nm"]), tuple(m["end_nm"])))
        return f"{net} track {m['layer']} {f(a)}>{f(b)}"
    if m["kind"] == "arc":
        return (f"{net} arc {m['layer']} {f(m['center_nm'])} r{m['radius_nm'] / NM:.3f} "
                f"{m['start_angle_udeg'] / 1e6:.3f}>{m['end_angle_udeg'] / 1e6:.3f}")
    if m["kind"] == "via":
        return f"{net} via Multi-Layer {f(m['at_nm'])}"
    return f"{net} {m['kind']}"


def member_items(net: str, members: Iterable[dict[str, Any]]) -> list[dict[str, Any]]:
    out = []
    for k, m in enumerate(members):
        label = f"{net} {m['kind']} {k}"
        if m["kind"] == "track":
            out.append({"net": net, "layer": m["layer"], "core": ("seg", tuple(m["start_nm"]), tuple(m["end_nm"])),
                        "r": m["width_nm"] / 2, "label": label, "key": member_key(net, m)})
        elif m["kind"] == "arc":
            pts, key = copper_check._arc_points(m), member_key(net, m)
            out += [{"net": net, "layer": m["layer"], "core": ("seg", a, b), "r": m["width_nm"] / 2, "label": label,
                     "key": key} for a, b in zip(pts, pts[1:])]
        elif m["kind"] == "via":
            p = tuple(m["at_nm"])
            out.append({"net": net, "layer": "Multi-Layer", "core": ("seg", p, p), "r": m["diameter_nm"] / 2,
                        "label": label, "key": member_key(net, m)})
    return out


class Field:
    """Obstacles of one board (all layers) with a 1 mm bucket index and the clearance table."""

    def __init__(self, ctx: dict[str, Any], copper: Iterable[dict[str, Any]] = (), notes: list[str] | None = None,
                 replaced: Iterable[str] = ()):
        parsed = copper_check._context([ctx])
        self.pads = parsed["pads"]
        self.gaps: dict[str, int] = parsed["gaps"]
        self.default = parsed["default_gap"]
        if self.default is None:
            self.default = max(self.gaps.values(), default=int(0.2 * NM))
            if notes is not None and not self.gaps:
                notes.append("resolver: the context has no clearance rule; 0.2 mm assumed")
        self.items: list[dict[str, Any]] = []
        self.dead: set[int] = set()  # items replaced by a shove (ROUTE-DSL1D-A); never judged again
        self.buckets: dict[tuple[int, int], list[int]] = {}
        self.pad = 0.0
        self.add(dict(p, net=p["net"]) for _, p in sorted(parsed["pads"].items()))
        for row in _rows(ctx.get("obstacles")):
            if row.get("kind") == "keepout":
                box = tuple(round(row[k] * NM) for k in ("l", "b", "r", "t"))
                self.add([{"net": None, "keepout": True, "layer": row.get("layer") or "*", "core": ("rect", box),
                           "r": 0.0, "label": row.get("ref") or f"keepout {_mm(box[:2])}"}])
        self.add(_copper_items(copper, replaced))
        box = ctx.get("board_outline_mm") or ctx.get("obstacle_area_mm")
        self.bounds = tuple(round(v * NM) for v in box) if box else None
        if notes is not None and box and not ctx.get("board_outline_mm"):
            notes.append("resolver: no board_outline_mm in the context; obstacle_area_mm bounds the search")

    def add(self, items: Iterable[dict[str, Any]]) -> None:
        for it in items:
            k = len(self.items)
            self.items.append(it)
            l, b, r, t = self._box(it)
            for cx in range(math.floor(l / CELL), math.floor(r / CELL) + 1):
                for cy in range(math.floor(b / CELL), math.floor(t / CELL) + 1):
                    self.buckets.setdefault((cx, cy), []).append(k)

    @staticmethod
    def _box(it):
        c, r = it["core"], it["r"]
        if c[0] == "rect":
            l, b, rr, t = c[1]
        else:
            (x1, y1), (x2, y2) = c[1], c[2]
            l, b, rr, t = min(x1, x2), min(y1, y2), max(x1, x2), max(y1, y2)
        return l - r, b - r, rr + r, t + r

    def gap(self, net: str | None, other: str | None) -> int:
        return max(self.gaps.get(net, self.default) if net else self.default,
                   self.gaps.get(other, self.default) if other else self.default)

    def blocker(self, a: tuple[int, int], b: tuple[int, int], net: str, layer: str, halfw: float,
                skip: Any = None) -> str | None:
        """The label of the first obstacle (index order) the segment a-b of ``net`` would come too close to. Movable
        items of the paths in ``skip`` (a shove head's view, ROUTE-DSL1D-A) do not count."""
        return next(self._hits(a, b, net, layer, halfw, skip), None)

    def blockers(self, a: tuple[int, int], b: tuple[int, int], net: str, layer: str, halfw: float) -> list[str]:
        """Every obstacle label (index order, once each) the segment a-b of ``net`` comes too close to (ROUTE-FEAS3:
        a wall names all of them, not only the first)."""
        out: list[str] = []
        for lab in self._hits(a, b, net, layer, halfw, None):
            if lab not in out:
                out.append(lab)
        return out

    def _hits(self, a, b, net, layer, halfw, skip):
        if self.bounds:
            l, bb, r, t = self.bounds
            m = halfw + self.gap(net, None)
            for p in (a, b):
                if not (l + m <= p[0] <= r - m and bb + m <= p[1] <= t - m):
                    yield OUTLINE
                    break
        reach = halfw + max(self.gaps.values(), default=self.default) + self.default + SAFETY_NM
        lo_x, hi_x = min(a[0], b[0]) - reach, max(a[0], b[0]) + reach
        lo_y, hi_y = min(a[1], b[1]) - reach, max(a[1], b[1]) + reach
        cand: set[int] = set()
        for cx in range(math.floor(lo_x / CELL), math.floor(hi_x / CELL) + 1):
            for cy in range(math.floor(lo_y / CELL), math.floor(hi_y / CELL) + 1):
                cand.update(self.buckets.get((cx, cy), ()))
        seg = ("seg", a, b)
        for k in sorted(cand):
            it = self.items[k]
            if k in self.dead or (skip and it.get("movable") and it.get("owner") in skip):
                continue
            if not it.get("keepout") and it["net"] == net and net:
                continue
            if it["layer"] not in (layer, "Multi-Layer", "*", "Keep-Out Layer"):
                continue
            d = copper_check._core_dist(seg, it["core"])[0] - it["r"] - halfw
            if d < self.gap(net, it["net"]) + SAFETY_NM:
                yield it["label"]

    def clash(self, it: dict[str, Any], ignore: Any = None) -> tuple[dict[str, Any], int, int] | None:
        """The worst clearance violation of the check item ``it`` (a ``member_items`` row) against the field
        (ROUTE-VERIFY1): ``(obstacle, gap_nm, required_nm)`` with the smallest gap minus required, else None. The
        exact clearance (no SAFETY_NM), as the copper check judges it; a Multi-Layer item (a via) meets every layer;
        dead items, same-net copper and items for which ``ignore(item)`` is true do not count."""
        net, layer = it["net"], it["layer"]
        l, b, r, t = self._box(it)
        reach = max(self.gaps.values(), default=self.default) + self.default + SAFETY_NM
        cand: set[int] = set()
        for cx in range(math.floor((l - reach) / CELL), math.floor((r + reach) / CELL) + 1):
            for cy in range(math.floor((b - reach) / CELL), math.floor((t + reach) / CELL) + 1):
                cand.update(self.buckets.get((cx, cy), ()))
        worst = None
        for k in sorted(cand):
            ob = self.items[k]
            if k in self.dead or (ignore is not None and ignore(ob)):
                continue
            if not ob.get("keepout") and ob["net"] == net and net:
                continue
            if layer != "Multi-Layer" and ob["layer"] not in (layer, "Multi-Layer", "*", "Keep-Out Layer"):
                continue
            d = copper_check._core_dist(it["core"], ob["core"])[0] - ob["r"] - it["r"]
            need = self.gap(net, ob["net"])
            if d < need and (worst is None or d - need < worst[1] - worst[2]):
                worst = (ob, round(d), need)
        return worst

    def open_nets(self, members: dict[str, list[dict[str, Any]]], nets: Iterable[str]) -> list[dict[str, Any]]:
        """Nets whose context pads the copper of this run does not join into one island (ROUTE-DSL1B5): per net the
        pad islands, sorted; a leg that stops short of its pad or via leaves its pads in separate islands."""
        out = []
        for net in sorted(set(nets)):
            pads = [dict(p, label=lab) for lab, p in sorted(self.pads.items()) if p["net"] == net]
            items = pads + member_items(net, members.get(net, []))
            par = list(range(len(items)))

            def find(i):
                while par[i] != i:
                    par[i] = par[par[i]]; i = par[i]
                return i
            for i in range(len(items)):
                for j in range(i + 1, len(items)):
                    li, lj = items[i]["layer"], items[j]["layer"]
                    if (li == lj or "Multi-Layer" in (li, lj)) and copper_check._gap(items[i], items[j])[0] <= JOIN_NM:
                        par[find(i)] = find(j)
            islands: dict[int, list[str]] = {}
            for k, p in enumerate(pads):
                islands.setdefault(find(k), []).append(p["label"])
            if len(islands) > 1:
                out.append({"net": net, "islands": sorted(islands.values())})
        return out

    def fingerprint(self, a: tuple[int, int], b: tuple[int, int], *, net: str, layer: str, width: int, step: int,
                    margin: int, limit: int = 400_000, skip: Any = None) -> str:
        """``sha256:<hex>`` of everything ``solve_leg`` reads for this leg (ROUTE-DSL1B3, owner H199): the leg spec,
        the board bounds with the net's outline gap, and every obstacle that can judge the leg (same layer, other
        net or keepout) whose box meets the search window (leg box + margin) inflated by the blocker reach, each with
        the clearance that applies to it. An equal fingerprint means a fresh solve returns the same points. With
        ``skip`` (a shove head, ROUTE-DSL1D-B) each row also says whether the solve sees through it; without it the
        rows are unchanged, so walkaround locks stay valid."""
        halfw = width / 2
        reach = halfw + max(self.gaps.values(), default=self.default) + self.default + SAFETY_NM
        lo_x, hi_x = min(a[0], b[0]) - margin - reach, max(a[0], b[0]) + margin + reach
        lo_y, hi_y = min(a[1], b[1]) - margin - reach, max(a[1], b[1]) + margin + reach
        items = []
        for k, it in enumerate(self.items):
            if k in self.dead:
                continue
            if not it.get("keepout") and it["net"] == net and net:
                continue
            if it["layer"] not in (layer, "Multi-Layer", "*", "Keep-Out Layer"):
                continue
            l, bb, r, t = self._box(it)
            if r < lo_x or l > hi_x or t < lo_y or bb > hi_y:
                continue
            items.append([it["net"], it["layer"], bool(it.get("keepout")), [list(v) if isinstance(v, tuple) else v
                          for v in it["core"]], it["r"], self.gap(net, it["net"])]
                         + ([bool(it.get("movable") and it.get("owner") in skip)] if skip is not None else []))
        items.sort(key=lambda row: json.dumps(row, sort_keys=True))
        spec = {"net": net, "layer": layer, "a": list(a), "b": list(b), "width": width, "step": step,
                "margin": margin, "limit": limit, "bounds": list(self.bounds) if self.bounds else None,
                "outline_gap": self.gap(net, None), "safety": SAFETY_NM, "turn": list(TURN), "items": items}
        return "sha256:" + hashlib.sha256(json.dumps(spec, sort_keys=True, separators=(",", ":")).encode()).hexdigest()

    # -- shove support (ROUTE-DSL1D-A, owner H200) --
    def hits(self, items: Iterable[dict[str, Any]], net: str, owners: Any) -> dict[int, set[int]]:
        """``{owner path: {item index}}`` of the movable items of ``owners`` that ``items`` (the head) come too close to."""
        out: dict[int, set[int]] = {}
        spread = max(self.gaps.values(), default=self.default) + self.default + SAFETY_NM
        for it in items:
            l, b, r, t = self._box(it)
            cand: set[int] = set()
            for cx in range(math.floor((l - spread) / CELL), math.floor((r + spread) / CELL) + 1):
                for cy in range(math.floor((b - spread) / CELL), math.floor((t + spread) / CELL) + 1):
                    cand.update(self.buckets.get((cx, cy), ()))
            for k in sorted(cand):
                o = self.items[k]
                if k in self.dead or not o.get("movable") or o.get("owner") not in owners or o["net"] == net:
                    continue
                if it["layer"] != o["layer"] and "Multi-Layer" not in (it["layer"], o["layer"]):
                    continue
                d = copper_check._core_dist(it["core"], o["core"])[0] - it["r"] - o["r"]
                if d < self.gap(net, o["net"]) + SAFETY_NM:
                    out.setdefault(o["owner"], set()).add(k)
        return out

    def kill(self, owner: int) -> None:
        self.dead.update(k for k, it in enumerate(self.items) if it.get("owner") == owner)

    def state(self) -> tuple[int, frozenset[int]]:
        return len(self.items), frozenset(self.dead)

    def rollback(self, state: tuple[int, frozenset[int]]) -> None:
        n, dead = state
        del self.items[n:]
        self.dead = set(dead)
        for lst in self.buckets.values():
            while lst and lst[-1] >= n:
                lst.pop()

    def push(self, at: tuple[int, int], *, net: str, r: float, layers: Iterable[str], step: int,
             limit: int) -> tuple[int, int] | None:
        """The nearest clear spot for a via of radius ``r`` at ``at``: rings of ``step`` up to ``limit``, the eight
        45-degree directions in ``DIRS`` order per ring (deterministic); None when every spot is blocked."""
        for k in range(1, limit // step + 1):
            for dx, dy in DIRS:
                s = k * step / (math.sqrt(2) if dx and dy else 1)
                q = (at[0] + round(dx * s), at[1] + round(dy * s))
                if all(self.blocker(q, q, net, lay, r) is None for lay in layers):
                    return q
        return None


def _octile(dx: float, dy: float) -> float:
    dx, dy = abs(dx), abs(dy)
    return max(dx, dy) + (math.sqrt(2) - 1) * min(dx, dy)


def _finish(a: tuple[int, int], b: tuple[int, int]) -> list[tuple[int, int]]:
    """Points from a grid node to an off-grid end, octilinear: straight first, then one 45-degree leg."""
    dx, dy = b[0] - a[0], b[1] - a[1]
    if dx == 0 or dy == 0 or abs(dx) == abs(dy):
        return [a, b]
    s = min(abs(dx), abs(dy))
    if abs(dx) > abs(dy):
        mid = (b[0] - int(math.copysign(s, dx)), a[1])
    else:
        mid = (a[0], b[1] - int(math.copysign(s, dy)))
    return [a, mid, b]


def solve_leg(field: Field, a: tuple[int, int], b: tuple[int, int], *, net: str, layer: str, width: int,
              step: int, margin: int, limit: int = 400_000, skip: Any = None) -> list[tuple[int, int]]:
    """An octilinear path a -> b on ``layer`` that keeps clearance; points include a and b."""
    halfw = width / 2
    for p in (a, b):
        lab = field.blocker(p, p, net, layer, halfw, skip)
        if lab:
            raise DesignError("ROUTE_SOLVE_BLOCKED", f"{net} on {layer}: point {_mm(p)} is inside {lab} plus "
                              "clearance; move the waypoint or the anchor", net=net, layer=layer, obstacle=lab)
    direct = _finish(a, b)
    if all(field.blocker(p, q, net, layer, halfw, skip) is None for p, q in zip(direct, direct[1:])):
        return direct
    pt = lambda i, j: (a[0] + i * step, a[1] + j * step)  # noqa: E731
    lo_x, hi_x = min(a[0], b[0]) - margin, max(a[0], b[0]) + margin
    lo_y, hi_y = min(a[1], b[1]) - margin, max(a[1], b[1]) + margin
    if field.bounds:
        lo_x, lo_y = max(lo_x, field.bounds[0]), max(lo_y, field.bounds[1])
        hi_x, hi_y = min(hi_x, field.bounds[2]), min(hi_y, field.bounds[3])
    imin, imax = math.ceil((lo_x - a[0]) / step), math.floor((hi_x - a[0]) / step)
    jmin, jmax = math.ceil((lo_y - a[1]) / step), math.floor((hi_y - a[1]) / step)
    fx, fy = (b[0] - a[0]) / step, (b[1] - a[1]) / step
    goals = {(math.floor(fx) + u, math.floor(fy) + v) for u in (0, 1) for v in (0, 1)}
    hits: dict[str, int] = {}
    edge: dict[tuple[int, int, int], bool] = {}

    def free(i, j, d):
        key = (i, j, d)
        if key not in edge:
            lab = field.blocker(pt(i, j), pt(i + DIRS[d][0], j + DIRS[d][1]), net, layer, halfw, skip)
            edge[key] = lab is None
            if lab:
                hits[lab] = hits.get(lab, 0) + 1
        return edge[key]

    h0 = _octile(b[0] - a[0], b[1] - a[1]) / step
    heap = [(h0, h0, 0, 0, -1)]
    best = {(0, 0, -1): 0.0}
    parent: dict[tuple[int, int, int], tuple[int, int, int] | None] = {(0, 0, -1): None}
    done, n = set(), 0
    while heap:
        f, h, i, j, d = heapq.heappop(heap)
        state = (i, j, d)
        if state in done:
            continue
        done.add(state)
        if (i, j) in goals:
            tail = _finish(pt(i, j), b)
            if all(field.blocker(p, q, net, layer, halfw, skip) is None for p, q in zip(tail, tail[1:])):
                nodes = []
                while state is not None:
                    nodes.append(state); state = parent[state]
                nodes.reverse()
                pts = [pt(s[0], s[1]) for k, s in enumerate(nodes) if k == 0 or k == len(nodes) - 1 or
                       s[2] != nodes[k + 1][2]]
                out = []
                for p in pts + tail[1:]:
                    if not out or p != out[-1]:
                        out.append(p)
                return out
        n += 1
        if n > limit:
            raise DesignError("ROUTE_SOLVE_LIMIT", f"{net} on {layer}: no path from {_mm(a)} to {_mm(b)} within "
                              f"{limit} search steps; add a waypoint", net=net, layer=layer)
        g = best[state]
        for nd, (dx, dy) in enumerate(DIRS):
            turn = 0 if d < 0 else min((nd - d) % 8, (d - nd) % 8)
            if turn > 2:
                continue
            ni, nj = i + dx, j + dy
            if not (imin <= ni <= imax and jmin <= nj <= jmax) or not free(i, j, nd):
                continue
            ng = g + (math.sqrt(2) if dx and dy else 1.0) + TURN[turn]
            ns = (ni, nj, nd)
            if ng < best.get(ns, math.inf):
                best[ns] = ng; parent[ns] = state
                nh = _octile(b[0] - a[0] - ni * step, b[1] - a[1] - nj * step) / step
                heapq.heappush(heap, (ng + nh, nh, ni, nj, nd))
    straight = field.blocker(a, b, net, layer, halfw, skip)
    worst = sorted(hits.items(), key=lambda kv: (-kv[1], kv[0]))[0][0] if hits else straight
    raise DesignError("ROUTE_UNSOLVABLE", f"{net} on {layer}: no path from {_mm(a)} to {_mm(b)}; blocked by {worst}"
                      + (f" (the straight leg hits {straight})" if straight and straight != worst else "")
                      + "; the resolver adds no vias or layers: add a waypoint, a via or move parts",
                      net=net, layer=layer, obstacle=worst)


__all__ = ["Field", "member_items", "solve_leg"]
