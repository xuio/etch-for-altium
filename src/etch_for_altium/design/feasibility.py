"""Routability report (ROUTE-FEAS1, owner H223): advisory, offline; it measures and explains, it never draws.

``route_feasibility(context, copper)`` reads a ``pcb.routing.context`` reply and the copper IR docs on the board,
builds the resolver's obstacle field (``resolve.Field``: pads, keepouts, copper, board outline, the clearance
table) and reports, for the connections the copper leaves open (per net: pad islands joined by an MST of pad
distances, as a ratsnest would; or the ``edges`` given):

(a) ``gaps``: per signal layer, each passage between two obstacles (or an obstacle and the board outline) whose
    straight gate is crossed by more open edges than tracks of the rule width + clearance fit through it:
    ``over`` = demand - capacity, the two bounding objects and their nets, and the edges that cross it.
    Demand is the straight ratsnest line; an edge may still go round (advisory).
(b) ``escapes``: each pad of an open edge reaches a free via site (the net's via rule, clear on every signal layer)
    on its own layer within ``escape`` of the pad, or another layer through its own hole / island via; else the
    objects that stopped the search.
(e) ``via_sites`` (ROUTE-FEAS4): per SMD pad of an open edge, the legal via sites within ``escape`` (count, nearest)
    and the blocker keys of the refused candidates.
(c) ``edges``: per open edge, whether a path exists through free space on the signal layers (one net at a time,
    with vias of the net's rule, within ``margin`` of the edge box): ``possible`` true / false (with the wall
    objects that stopped the search most often) / null (search budget ran out). Never emitted as copper.

Every row carries an advisory code (``ROUTE_FEAS_*``); nothing is refused or raised for a finding. Deterministic:
integer grid anchored at each search start, fixed direction order, sorted output; the same input gives the same
report (``report_sha256`` over the JSON without the text table)."""
from __future__ import annotations

import hashlib
import heapq
import json
import math
from typing import Any, Iterable

from .. import copper_check
from .core import DesignError
from .resolve import DIRS, OUTLINE, Field, _copper_items, _octile, _rows

NM = 1_000_000
DEFAULT_WIDTH_NM = 200_000
DEFAULT_VIA_NM = 600_000
DEFAULT_HOLE_NM = 300_000
VIA_COST_NM = 1_000_000  # a via costs as much as 1 mm of track in the edge search
SCHEMA = "org.etch.route-feasibility"


def _mm(v: float) -> float:
    return round(v / NM, 4)


def _pt(p: Iterable[float]) -> list[float]:
    return [_mm(c) for c in p]


def _rule(rules: dict[str, Any] | None, block: str, key: str) -> dict[str, int]:
    out = {}
    for r in _rows((rules or {}).get(block)):
        if r.get("layer", "*") == "*" and isinstance(r.get(key), (int, float)):
            out[r["net"]] = round(r[key] * NM)
    return out


def _signal_layers(ctx: dict[str, Any]) -> list[str]:
    rows = [r for r in _rows(ctx.get("layers")) if r.get("kind") == "signal"]
    return [r["name"] for r in sorted(rows, key=lambda r: (r.get("layer_id") or 0, r["name"]))] or ["Top Layer"]


# ---------------------------------------------------------------- geometry (closest points between cores)
def _pseg(p, a, b):
    ax, ay = a; dx, dy = b[0] - ax, b[1] - ay
    L = dx * dx + dy * dy
    t = 0.0 if L == 0 else max(0.0, min(1.0, ((p[0] - ax) * dx + (p[1] - ay) * dy) / L))
    q = (ax + t * dx, ay + t * dy)
    return math.hypot(p[0] - q[0], p[1] - q[1]), q


def _segs(core) -> list[tuple[Any, Any]]:
    if core[0] == "seg":
        return [(core[1], core[2])]
    l, b, r, t = core[1]
    return [((l, b), (r, b)), ((r, b), (r, t)), ((r, t), (l, t)), ((l, t), (l, b))]


def _closest(ca, cb) -> tuple[float, tuple[float, float], tuple[float, float]]:
    """Core-to-core distance and the two closest points (one on each core)."""
    best = None
    for a1, a2 in _segs(ca):
        for b1, b2 in _segs(cb):
            if copper_check._seg_seg(a1, a2, b1, b2)[0] == 0:
                return 0.0, a1, a1
            for p, (s, e), first in ((a1, (b1, b2), True), (a2, (b1, b2), True), (b1, (a1, a2), False),
                                     (b2, (a1, a2), False)):
                d, q = _pseg(p, s, e)
                if best is None or d < best[0]:
                    best = (d, p, q) if first else (d, q, p)
    return best


def _crosses(p1, p2, q1, q2) -> bool:
    c = copper_check._cross
    d1, d2, d3, d4 = c(q1, q2, p1), c(q1, q2, p2), c(p1, p2, q1), c(p1, p2, q2)
    return ((d1 > 0) != (d2 > 0)) and ((d3 > 0) != (d4 > 0)) and 0 not in (d1, d2, d3, d4)


def _meets(p1, p2, q1, q2) -> bool:
    """Segments p1-p2 and q1-q2 meet (touching counts: a grid path may step onto a gate end) (ROUTE-FEAS3)."""
    c = copper_check._cross
    d1, d2, d3, d4 = c(q1, q2, p1), c(q1, q2, p2), c(p1, p2, q1), c(p1, p2, q2)
    if d1 == d2 == d3 == d4 == 0:  # collinear: overlapping boxes
        return all(max(min(p1[i], p2[i]), min(q1[i], q2[i])) <= min(max(p1[i], p2[i]), max(q1[i], q2[i]))
                   for i in (0, 1))
    return d1 * d2 <= 0 and d3 * d4 <= 0


# ---------------------------------------------------------------- open edges
def _open_edges(field: Field, by_net: dict[str, list[dict[str, Any]]], nets: set[str] | None) -> list[dict[str, Any]]:
    """Per net: pad islands joined by that net's copper (as resolve.Field.open_nets), then an MST over the islands
    with pad-centre distances; each MST link is one open edge (from / to pad labels, sorted)."""
    pads_by_net: dict[str, list[str]] = {}
    for lab, p in sorted(field.pads.items()):
        if p["net"] and (nets is None or p["net"] in nets):
            pads_by_net.setdefault(p["net"], []).append(lab)
    out = []
    for net, labs in sorted(pads_by_net.items()):
        if len(labs) < 2:
            continue
        found = field.open_nets(by_net, [net])
        islands = found[0]["islands"] if found else [labs]
        if len(islands) < 2:
            continue
        cen = {lab: _centre(field.pads[lab]) for lab in labs}
        links = []
        for i in range(len(islands)):
            for j in range(i + 1, len(islands)):
                d, a, b = min((math.dist(cen[a], cen[b]), a, b) for a in islands[i] for b in islands[j])
                links.append((d, i, j, a, b))
        par = list(range(len(islands)))

        def find(i):
            while par[i] != i:
                par[i] = par[par[i]]; i = par[i]
            return i
        for d, i, j, a, b in sorted(links):
            if find(i) != find(j):
                par[find(i)] = find(j)
                a, b = sorted((a, b))
                out.append({"net": net, "from": a, "to": b, "length_mm": _mm(d)})
    return sorted(out, key=lambda e: (e["net"], e["from"], e["to"]))


def _centre(item) -> tuple[int, int]:
    c = item["core"]
    if c[0] == "rect":
        l, b, r, t = c[1]
        return (round((l + r) / 2), round((b + t) / 2))
    return (round((c[1][0] + c[2][0]) / 2), round((c[1][1] + c[2][1]) / 2))


# ---------------------------------------------------------------- the report
class _Feas:
    def __init__(self, ctx, copper, grid, margin, escape, budget):
        self.ctx = ctx
        self.field = Field(ctx, copper)
        rules = ctx.get("rules")
        self.widths, self.vias = _rule(rules, "width", "preferred"), _rule(rules, "via", "preferred_d")
        self.holes = _rule(rules, "via", "preferred_hole")
        self.layers = _signal_layers(ctx)
        self.step, self.margin, self.escape, self.budget = grid, margin, escape, budget
        self.by_net: dict[str, list[dict[str, Any]]] = {}
        for doc in copper:
            for res in (doc.get("resources") if isinstance(doc, dict) and "resources" in doc else [doc]):
                self.by_net.setdefault(res["net"], []).extend(res.get("members") or [])
        self.free_cache: dict[Any, str | None] = {}
        self.nodes: dict[str, dict[str, Any] | None] = {}
        self.keys: dict[str, str] = {}  # label -> content key (ROUTE-FEAS3); pads / keepouts / outline: the label
        for it in self.field.items:
            self.keys.setdefault(it["label"], it.get("key") or it["label"])
        self.paths: dict[tuple[str, str, str], list[tuple[str, tuple[int, int]]]] = {}
        self._gate_cache: dict[int, dict[tuple[str, str, str], tuple]] = {}

    def keyed(self, labels):
        return [self.keys.get(lab, lab) for lab in labels]

    def node(self, lab, net=None):
        """An edge end (ROUTE-FEAS2): a pad label, a via of the edge's net by its copper label (``NET via K``) or a
        free via site ``via@X,Y`` (mm; the net's via rule). Vias reach every signal layer (``Multi-Layer``)."""
        if lab in self.field.pads:
            return self.field.pads[lab]
        if lab not in self.nodes:
            hit = None
            if lab.startswith("via@"):
                try:
                    x, y = (round(float(v) * NM) for v in lab[4:].split(","))
                    hit = {"net": net, "layer": "Multi-Layer", "core": ("seg", (x, y), (x, y)), "label": lab}
                except ValueError:
                    hit = None
            elif lab.rsplit(" ", 2)[-2:-1] == ["via"]:
                hit = next((it for it in self.field.items if it["label"] == lab), None)
            self.nodes[lab] = hit
        n = self.nodes[lab]
        if n is None or (net is not None and n.get("net") != net):
            raise DesignError("ROUTE_FEAS_INPUT", f"edge end {lab}: not a pad, not a via of net {net} "
                              "('NET via K' as in the copper) and not a via site via@X,Y (mm)")
        if n.get("r") is None:
            n["r"] = self.via_r(n["net"])
        return n

    def width(self, net):
        return self.widths.get(net, DEFAULT_WIDTH_NM)

    def via_r(self, net):
        return self.vias.get(net, DEFAULT_VIA_NM) / 2

    def hole_r(self, net):
        return self.holes.get(net, DEFAULT_HOLE_NM) / 2

    def pad_layers(self, lab):
        layer = self.node(lab)["layer"]
        return list(self.layers) if layer == "Multi-Layer" else [layer]

    def blocked(self, p, q, net, layer, halfw):
        key = (p, q, net, layer, halfw)
        if key not in self.free_cache:
            self.free_cache[key] = self.field.blocker(p, q, net, layer, halfw)
        return self.free_cache[key]

    def via_blocker(self, p, net):
        r = self.via_r(net)
        for layer in self.layers:
            lab = self.blocked(p, p, net, layer, r)
            if lab:
                return lab
        return None

    def _search(self, a, net, starts, box, goal, via_ok, no_via=()):
        """A* / flood over (layer, i, j) on a grid anchored at ``a``; ``goal(layer, point)`` -> extra cost or None.
        ``no_via``: pad labels no via may overlap (no via in an SMD pad). Returns (state path or None, hits,
        exhausted); ``self.path`` = the states from a start to the goal."""
        step, halfw = self.step, self.width(net) / 2
        pt = lambda i, j: (a[0] + i * step, a[1] + j * step)  # noqa: E731
        lo_x, lo_y, hi_x, hi_y = box
        if self.field.bounds:
            lo_x, lo_y = max(lo_x, self.field.bounds[0]), max(lo_y, self.field.bounds[1])
            hi_x, hi_y = min(hi_x, self.field.bounds[2]), min(hi_y, self.field.bounds[3])
        imin, imax = math.ceil((lo_x - a[0]) / step), math.floor((hi_x - a[0]) / step)
        jmin, jmax = math.ceil((lo_y - a[1]) / step), math.floor((hi_y - a[1]) / step)
        hits: dict[str, int] = {}

        def note(lab):
            if lab:
                hits[lab] = hits.get(lab, 0) + 1
            return lab
        heap = [(0.0, 0, L, 0, 0) for L in sorted(starts)]
        best = {(L, 0, 0): 0.0 for L in starts}
        prev: dict[tuple, tuple] = {}
        self.path = []
        done, n = set(), 0
        while heap:
            g, _, L, i, j = heapq.heappop(heap)
            if (L, i, j) in done:
                continue
            done.add((L, i, j))
            p = pt(i, j)
            if goal(L, p) is not None:
                s = (L, i, j)
                self.path = [s]
                while s in prev:
                    s = prev[s]
                    self.path.append(s)
                self.path.reverse()
                return (L, i, j), hits, False
            n += 1
            if n > self.budget:
                return None, hits, True
            for dx, dy in DIRS:
                ni, nj = i + dx, j + dy
                if not (imin <= ni <= imax and jmin <= nj <= jmax) or (L, ni, nj) in done:
                    continue
                if note(self.blocked(p, pt(ni, nj), net, L, halfw)):
                    continue
                ng = g + (math.sqrt(2) if dx and dy else 1.0)
                if ng < best.get((L, ni, nj), math.inf):
                    best[(L, ni, nj)] = ng
                    prev[(L, ni, nj)] = (L, i, j)
                    heapq.heappush(heap, (ng, len(best), L, ni, nj))
            if via_ok and len(self.layers) > 1 and not self._in_pads(p, net, no_via) \
                    and not note(self.via_blocker(p, net)):
                for M in self.layers:
                    ng = g + VIA_COST_NM / step
                    if M != L and ng < best.get((M, i, j), math.inf):
                        best[(M, i, j)] = ng
                        prev[(M, i, j)] = (L, i, j)
                        heapq.heappush(heap, (ng, len(best), M, i, j))
        return None, hits, False

    def _in_pads(self, p, net, labs):
        r = self.via_r(net)
        for lab in labs:
            pad = self.field.pads[lab]
            if copper_check._core_dist(("seg", p, p), pad["core"])[0] - pad.get("r", 0) < r:
                return True
        return False

    def _split(self, hits, labs, k=3):
        """(wall, pocket): ``pocket`` = hit pads of the endpoints' own parts (fixed neighbours), ``wall`` = the
        other objects (what can move), most hits first."""
        parts = {lab.rsplit(".", 1)[0] for lab in labs}
        own = {lab: n for lab, n in hits.items() if lab in self.field.pads and lab.rsplit(".", 1)[0] in parts}
        rest = {lab: n for lab, n in hits.items() if lab not in own}
        return self._top(rest, k), self._top(own, k)

    @staticmethod
    def _top(hits, k=3):
        return [lab for lab, _ in sorted(hits.items(), key=lambda kv: (-kv[1], kv[0]))[:k]]

    # (b) pin escape
    def escape_row(self, lab, island_has_via):
        p = self.field.pads[lab]
        net, c = p["net"], _centre(p)
        row = {"pad": lab, "net": net, "layer": p["layer"]}
        if p["layer"] == "Multi-Layer":
            return dict(row, ok=True, by="hole")
        if island_has_via:
            return dict(row, ok=True, by="island via")
        start = self.blocked(c, c, net, p["layer"], self.width(net) / 2)
        if start:
            return dict(row, ok=False, code="ROUTE_FEAS_ESCAPE_BLOCKED", blockers=[start],
                        why=f"a {_mm(self.width(net))} mm track does not fit at the pad centre")
        e = self.escape
        box = (c[0] - e, c[1] - e, c[0] + e, c[1] + e)
        def site(L, q):  # a via site is clear on every signal layer and lies outside the pad itself
            if self._in_pads(q, net, [lab]):
                return None
            return 0 if self.via_blocker(q, net) is None else None
        found, hits, _ = self._search(c, net, [p["layer"]], box, site, False)
        if found:
            q = (c[0] + found[1] * self.step, c[1] + found[2] * self.step)
            return dict(row, ok=True, by="via site", via_site_mm=_pt(q))
        blockers, pocket = self._split(hits, [lab])
        return dict(row, ok=False, code="ROUTE_FEAS_ESCAPE_BLOCKED", blockers=blockers or pocket, pocket=pocket,
                    why=f"no free via site within {_mm(e)} mm on {p['layer']}")

    # (d) via sites (ROUTE-FEAS4)
    def via_sites_row(self, lab, keep=8):
        """Every legal via site within ``escape`` of an SMD pad: grid points (anchored at the pad centre) where the
        net's via (``via`` rule: preferred diameter and hole) clears every other-net object on every signal layer
        by the clearance rule, its hole lies outside every pad, and a track of the net's width reaches it from the
        pad on the pad layer (or the annulus touches the pad). Pad sizes are the context's, already in board
        orientation (never swapped for a rotated pad); own-net copper and pads never block (contact allowed).
        Points whose hole falls in the pad itself are no candidates. Refused candidates name their blockers."""
        p = self.field.pads[lab]
        net, c, L0 = p["net"], _centre(p), p["layer"]
        step, e, r, hr = self.step, self.escape, self.via_r(net), self.hole_r(net)
        k = int(e // step)
        dist = lambda q: math.dist(q, c)  # noqa: E731
        pts = sorted(((c[0] + i * step, c[1] + j * step) for i in range(-k, k + 1) for j in range(-k, k + 1)
                      if math.hypot(i, j) * step <= e), key=lambda q: (dist(q), q))
        reach = self._reach(c, net, L0, k)
        ok, refused, by, unreachable = [], [], {}, 0
        for q in pts:
            if self._pad_gap(q, p) < hr:
                continue
            keys = []
            for L in self.layers:
                for b in self.field.blockers(q, q, net, L, r):
                    if b not in keys:
                        keys.append(b)
            why = "clearance" if keys else None
            if not keys:
                keys = [o for o, op in sorted(self.field.pads.items()) if o != lab and self._pad_gap(q, op) < hr]
                why = "hole_in_pad" if keys else None
            if keys:
                keys = self.keyed(keys)
                refused.append({"at_mm": _pt(q), "dist_mm": _mm(dist(q)), "why": why, "blocker_keys": keys})
                for b in keys:
                    by[b] = by.get(b, 0) + 1
            elif (round((q[0] - c[0]) / step), round((q[1] - c[1]) / step)) in reach or self._pad_gap(q, p) < r:
                ok.append(q)
            else:
                unreachable += 1
        row = {"pad": lab, "net": net, "layer": L0, "via_d_mm": _mm(2 * r), "hole_mm": _mm(2 * hr),
               "reach_mm": _mm(e), "count": len(ok), "unreachable": unreachable, "refused_count": len(refused),
               "refused_by": dict(sorted(by.items(), key=lambda kv: (-kv[1], kv[0]))), "refused": refused[:keep]}
        if ok:
            q = ok[0]
            row.update(code="ROUTE_FEAS_VIA_SITES", nearest_mm=_pt(q), nearest_dist_mm=_mm(dist(q)),
                       contact=[o for o, op in sorted(self.field.pads.items())
                                if op["net"] == net and self._pad_gap(q, op) < r])
        else:
            row.update(code="ROUTE_FEAS_NO_VIA_SITE", nearest_mm=None, nearest_dist_mm=None, contact=[])
        return row

    @staticmethod
    def _pad_gap(q, pad):
        return copper_check._core_dist(("seg", q, q), pad["core"])[0] - pad.get("r", 0)

    def _reach(self, c, net, layer, k):
        """Grid offsets (i, j) within the escape box that a track of the net reaches from the pad centre on the
        pad layer (flood, no vias)."""
        step, halfw = self.step, self.width(net) / 2
        pt = lambda ij: (c[0] + ij[0] * step, c[1] + ij[1] * step)  # noqa: E731
        if self.blocked(c, c, net, layer, halfw):
            return set()
        seen, todo = {(0, 0)}, [(0, 0)]
        while todo:
            ij = todo.pop()
            for dx, dy in DIRS:
                n = (ij[0] + dx, ij[1] + dy)
                if n in seen or max(abs(n[0]), abs(n[1])) > k or self.blocked(pt(ij), pt(n), net, layer, halfw):
                    continue
                seen.add(n)
                todo.append(n)
        return seen

    # (c) per edge
    def _route(self, e):
        """One edge alone: (possible True/False/None, how, path points [(layer, point)], hits, search args)."""
        net, A, B = e["net"], self.node(e["from"]), self.node(e["to"])
        a, b = _centre(A), _centre(B)
        halfw = self.width(net) / 2
        la, lb = self.pad_layers(e["from"]), self.pad_layers(e["to"])
        from .resolve import _finish
        for L in la:
            if L in lb:
                direct = _finish(a, b)
                if all(self.blocked(p, q, net, L, halfw) is None for p, q in zip(direct, direct[1:])):
                    return True, "straight", [(L, p) for p in direct], {}, None
        m = self.margin
        box = (min(a[0], b[0]) - m, min(a[1], b[1]) - m, max(a[0], b[0]) + m, max(a[1], b[1]) + m)
        reach = self.step * 1.5

        def goal(L, p):
            if L not in lb or math.dist(p, b) > reach:
                return None
            tail = _finish(p, b)
            return 0 if all(self.blocked(s, t, net, L, halfw) is None for s, t in zip(tail, tail[1:])) else None
        smd = [lab for lab in (e["from"], e["to"]) if self.node(lab)["layer"] != "Multi-Layer"]
        found, hits, exhausted = self._search(a, net, la, box, goal, True, smd)
        args = (a, b, net, la, lb, box, goal, smd, reach)
        if found:
            return True, "search", self._points(a, b), hits, args
        return (None if exhausted else False), None, [], hits, args

    def _points(self, a, b):
        """The last search path as (layer, point) from ``a`` to ``b`` (grid states, then the octilinear tail)."""
        from .resolve import _finish
        pts = [(L, (a[0] + i * self.step, a[1] + j * self.step)) for L, i, j in self.path]
        return pts + [(pts[-1][0], q) for q in _finish(pts[-1][1], b)[1:]]

    def edge_row(self, e):
        row = dict(e)
        ok, how, pts, hits, args = self._route(e)
        if ok:
            self.paths[(e["net"], e["from"], e["to"])] = pts
            used = [L for L, _ in pts]
            vias = sum(1 for s, t in zip(used, used[1:]) if s != t)
            return dict(row, possible=True, layers=sorted(set(used)), vias=vias, how=how)
        if ok is None:
            return dict(row, possible=None, code="ROUTE_FEAS_LIMIT", wall=self._top(hits),
                        wall_keys=self.keyed(self._top(hits)), why=f"search budget {self.budget} ran out")
        a, b, net, la, lb, box, goal, smd, reach = args
        m = self.margin
        # the wall: objects the searches from both ends hit (the boundary between the two reachable regions)
        back = self._search(b, net, lb, box, lambda L, p: 0 if L in la and math.dist(p, a) <= reach else None,
                            True, smd)[1]
        both = {lab: min(n, back[lab]) for lab, n in hits.items() if lab in back}
        wall, pocket = self._split(both or hits, [e["from"], e["to"]])
        if not wall:  # only fixed neighbours on both sides: name what the start's own search hit
            wall = self._split(hits, [e["from"], e["to"]])[0]
        out = dict(row, possible=False, code="ROUTE_FEAS_NO_PATH", wall=wall or pocket, pocket=pocket,
                   why=f"no path on {', '.join(self.layers)} with vias within {_mm(m)} mm of the edge box")
        cut = self._cut(a, b, net, la, box, goal, smd, hits, back)
        if cut:  # the net whose existing copper closes the edge: name the pieces a path would cross instead
            out.update(wall=cut[1], wall_nets=cut[0], wall_opens=cut[2])
            if len(cut[0]) == 1:
                out["wall_net"] = cut[0][0]
        out["wall_keys"] = self.keyed(out["wall"])
        return out

    def _cut(self, a, b, net, starts, box, goal, smd, hits, back, k=4):
        """(nets, labels): the first of the ``k`` most-hit nets, else the first pair of them (a multi-net wall
        such as two nets sharing a cut, ROUTE-FEAS2), whose routed copper (tracks, arcs, vias; never pads or
        keepouts), once removed, lets the search reach the goal; ``labels`` = EVERY piece of copper the found path
        comes too close to (ROUTE-FEAS3; not only the first per step); ``opens`` = removing exactly those pieces lets
        the search through. None when no single net and no pair opens the edge."""
        f = self.field
        movable = {k_: it for k_, it in enumerate(f.items)
                   if it.get("net") and it["net"] != net and not it.get("keepout") and it["label"] not in f.pads
                   and k_ not in f.dead}
        net_of = {it["label"]: it["net"] for it in movable.values()}
        score: dict[str, int] = {}
        for src in (hits, back):
            for lab, n in src.items():
                if lab in net_of:
                    score[net_of[lab]] = score.get(net_of[lab], 0) + n
        top = [n for n, _ in sorted(score.items(), key=lambda kv: (-kv[1], kv[0]))[:k]]
        for cn in [(n,) for n in top] + [(n, m) for i, n in enumerate(top) for m in top[i + 1:]]:
            gone = {k_ for k_, it in movable.items() if it["net"] in cn}
            cache, self.free_cache = self.free_cache, {}
            f.dead.update(gone)
            try:
                found = self._search(a, net, starts, box, goal, True, smd)[0]
                path = list(self.path)
            finally:
                f.dead.difference_update(gone)
                self.free_cache = cache
            if not found:
                continue
            self.path = path
            halfw, vr = self.width(net) / 2, self.via_r(net)
            crossed: list[str] = []
            pts = self._points(a, b)
            for (L, p), (M, q) in zip(pts, pts[1:]):
                labs = [x for N in self.layers for x in f.blockers(p, p, net, N, vr)] if L != M \
                    else f.blockers(p, q, net, L, halfw)
                crossed += [x for x in labs if x not in crossed]
            if crossed:
                wall = {k_ for k_, it in movable.items() if it["label"] in crossed}
                cache, self.free_cache = self.free_cache, {}
                f.dead.update(wall)
                try:
                    opens = self._search(a, net, starts, box, goal, True, smd)[0] is not None
                finally:
                    f.dead.difference_update(wall)
                    self.free_cache = cache
                return sorted(cn), crossed, opens
        return None

    # (a) gaps
    def gap_rows(self, edges, gap_max):
        f = self.field
        lines = [(e, _centre(self.node(e["from"])), _centre(self.node(e["to"]))) for e in edges]
        if not lines:
            return []
        gmax = max(f.gaps.values(), default=f.default)
        best = self.gates(gap_max)
        rows = []
        for (L, la, lb), (gap, pa, pb, na, nb) in sorted(best.items()):
            cross = [e for e, s, t in lines if e["net"] not in (na, nb) and la not in (e["from"], e["to"])
                     and lb not in (e["from"], e["to"]) and _crosses(s, t, pa, pb)]
            if not cross:
                continue
            w = max(self.width(e["net"]) for e in cross)
            cap = max(0, math.floor((gap - gmax) / (w + gmax)))
            if len(cross) <= cap:
                continue
            rows.append({"layer": L, "between": [la, lb], "between_keys": self.keyed([la, lb]), "nets": [na, nb],
                         "gap_mm": _mm(gap), "capacity": cap, "demand": len(cross), "over": len(cross) - cap,
                         "gate_mm": [_pt(pa), _pt(pb)], "edges": [f"{e['net']} {e['from']}-{e['to']}" for e in cross],
                         "code": "ROUTE_FEAS_GAP_OVER"})
        return sorted(rows, key=lambda r: (-r["over"], r["layer"], r["between"]))

    def gates(self, gap_max):
        """Every passage (layer, label a, label b) -> (gap, gate end a, gate end b, net a, net b) up to ``gap_max``."""
        if gap_max in self._gate_cache:
            return self._gate_cache[gap_max]
        f = self.field
        best: dict[tuple[str, str, str], tuple] = {}
        items = [(k, it) for k, it in enumerate(f.items)]
        for L in self.layers:
            on = [(k, it) for k, it in items if it["layer"] in (L, "Multi-Layer", "*", "Keep-Out Layer")]
            idx = {k for k, _ in on}
            for k, it in on:
                l, b, r, t = f._box(it)
                cand = set()
                for cx in range(math.floor((l - gap_max) / NM), math.floor((r + gap_max) / NM) + 1):
                    for cy in range(math.floor((b - gap_max) / NM), math.floor((t + gap_max) / NM) + 1):
                        cand.update(c for c in f.buckets.get((cx, cy), ()) if c > k and c in idx)
                for c in sorted(cand):
                    ob = f.items[c]
                    if ob["label"] == it["label"] or (it["net"] is not None and ob["net"] == it["net"]):
                        continue  # same-net copper is one body: no passage between its pieces
                    d, pa, pb = _closest(it["core"], ob["core"])
                    gap = d - it["r"] - ob["r"]
                    if 0 < gap <= gap_max:
                        self._gate(best, L, it, ob, gap, pa, pb)
                if f.bounds:  # gate to the board outline (perpendicular to the nearest side)
                    bl, bb, br, bt = f.bounds
                    for d, q, side in ((l - bl, (bl, None), "W"), (br - r, (br, None), "E"),
                                       (b - bb, (None, bb), "S"), (bt - t, (None, bt), "N")):
                        if 0 < d <= gap_max:
                            c = _centre(it)
                            pa = c
                            pb = (q[0], c[1]) if q[1] is None else (c[0], q[1])
                            self._gate(best, L, it, {"label": OUTLINE, "net": None, "layer": "*"}, d, pa, pb)
        self._gate_cache[gap_max] = best
        return best

    # (d) joint scoring (ROUTE-FEAS3)
    def shared_gaps(self, rows, gap_max):
        """Edges found possible alone whose paths pass one gate too narrow for all of them, and of which one no
        longer routes once the other's path is copper: a ``shared_gap`` note on each row (the narrowest such gate
        per pair; ``with`` = the other edges). Mutates ``rows``."""
        f = self.field
        gmax = max(f.gaps.values(), default=f.default)
        name = lambda e: f"{e['net']} {e['from']}-{e['to']}"  # noqa: E731
        live = [r for r in rows if r["possible"] is True and (r["net"], r["from"], r["to"]) in self.paths]
        if len(live) < 2:
            return
        crossing: dict[tuple, list[dict]] = {}
        for r in live:
            pts = self.paths[(r["net"], r["from"], r["to"])]
            xs, ys = [p[0] for _, p in pts], [p[1] for _, p in pts]
            for gk, (gap, pa, pb, na, nb) in self.gates(gap_max).items():
                if r["net"] in (na, nb) or gk[1] in (r["from"], r["to"]) or gk[2] in (r["from"], r["to"]):
                    continue
                if max(pa[0], pb[0]) < min(xs) or min(pa[0], pb[0]) > max(xs) or max(pa[1], pb[1]) < min(ys) \
                        or min(pa[1], pb[1]) > max(ys):
                    continue
                if any(L == M == gk[0] and _meets(p, q, pa, pb) for (L, p), (M, q) in zip(pts, pts[1:])):
                    crossing.setdefault(gk, []).append(r)
        best: dict[tuple[int, int], tuple] = {}  # (row i, row j) -> narrowest shared gate
        index = {id(r): i for i, r in enumerate(live)}
        for gk, rs in sorted(crossing.items()):
            gap = self.gates(gap_max)[gk][0]
            w = max(self.width(r["net"]) for r in rs)
            cap = max(0, math.floor((gap - gmax) / (w + gmax)))
            if len(rs) <= cap:
                continue
            for i, r1 in enumerate(rs):
                for r2 in rs[i + 1:]:
                    if r1["net"] == r2["net"]:
                        continue
                    pair = tuple(sorted((index[id(r1)], index[id(r2)])))
                    if pair not in best or (cap, gap, gk) < best[pair][:3]:
                        best[pair] = (cap, gap, gk)
        notes: dict[int, dict[tuple, list[str]]] = {}
        for (i, j), (cap, gap, gk) in sorted(best.items()):
            if self._together(live[i], live[j]) and self._together(live[j], live[i]):
                continue
            notes.setdefault(i, {}).setdefault((cap, gap, gk), []).append(name(live[j]))
            notes.setdefault(j, {}).setdefault((cap, gap, gk), []).append(name(live[i]))
        for i, per in notes.items():
            out = []
            for (cap, gap, gk), others in sorted(per.items()):
                _, pa, pb, na, nb = self.gates(gap_max)[gk]
                out.append({"code": "ROUTE_FEAS_SHARED_GAP", "layer": gk[0], "between": [gk[1], gk[2]],
                            "between_keys": self.keyed([gk[1], gk[2]]), "nets": [na, nb], "gap_mm": _mm(gap),
                            "capacity": cap, "gate_mm": [_pt(pa), _pt(pb)], "with": sorted(set(others))})
            live[i]["shared_gap"] = out

    def _together(self, r1, r2):
        """True when ``r2`` still routes with ``r1``'s path laid as copper (its width; vias of its rule)."""
        f, net = self.field, r1["net"]
        pts, halfw = self.paths[(net, r1["from"], r1["to"])], self.width(net) / 2
        items = []
        for (L, p), (M, q) in zip(pts, pts[1:]):
            if L != M:
                items.append({"net": net, "layer": "Multi-Layer", "core": ("seg", p, p), "r": self.via_r(net),
                              "label": f"{net} path via"})
            elif p != q:
                items.append({"net": net, "layer": L, "core": ("seg", p, q), "r": halfw, "label": f"{net} path"})
        state, cache = f.state(), self.free_cache
        self.free_cache = {}
        f.add(items)
        try:
            return self._route(r2)[0] is not False
        finally:
            f.rollback(state)
            self.free_cache = cache

    @staticmethod
    def _gate(best, L, it, ob, gap, pa, pb):
        (la, na, pa), (lb, nb, pb) = sorted(((it["label"], it["net"], pa), (ob["label"], ob["net"], pb)),
                                            key=lambda v: v[0])
        key = (L, la, lb)
        if key not in best or gap < best[key][0]:
            best[key] = (gap, tuple(pa), tuple(pb), na, nb)


def route_feasibility(context: dict[str, Any], copper: Iterable[dict[str, Any]] = (), *,
                      nets: Iterable[str] | None = None, skip_nets: Iterable[str] = (),
                      edges: Iterable[Any] | None = None, grid: Any = "0.1mm", margin: Any = "3mm",
                      escape: Any = "1.5mm", gap_max: Any = "1.5mm", budget: int = 60_000) -> dict[str, Any]:
    """The advisory routability report (module doc): ``{"schema", "advisory": true, "edges", "escapes", "gaps",
    "via_sites", "summary", "report_sha256", "text"}`` (``via_sites``: ``_Feas.via_sites_row``, ROUTE-FEAS4). ``context`` is a ``pcb.routing.context`` reply (``result`` unwrapped),
    ``copper`` the IR docs on the board (all of them stay obstacles; nothing is replaced). ``edges`` = explicit
    ``(net, from_pad, to_pad)`` triples instead of the open edges the copper leaves; ``nets`` / ``skip_nets``
    filter them. Never raises for a finding; ``DesignError`` only for bad input (``ROUTE_FEAS_INPUT``)."""
    from .route import length
    ctx = context.get("result", context) if isinstance(context, dict) else None
    if not isinstance(ctx, dict) or "pads" not in ctx:
        raise DesignError("ROUTE_FEAS_INPUT", "route_feasibility needs a pcb.routing.context reply (pads, layers, "
                          "rules, board_outline_mm or obstacle_area_mm)")
    copper = list(copper)
    fz = _Feas(ctx, copper, length(grid, "grid"), length(margin, "margin"), length(escape, "escape"), int(budget))
    keep = None if nets is None else set(nets)
    skip = set(skip_nets)
    if edges is None:
        todo = _open_edges(fz.field, fz.by_net, keep)
    else:
        todo = []
        for e in edges:
            net, a, b = e
            for lab in (a, b):
                if lab not in fz.field.pads and not (lab.startswith("via@") or " via " in lab):
                    raise DesignError("ROUTE_FEAS_INPUT", f"edge {net} {a}-{b}: no pad {lab} in the context")
                fz.node(lab, None if lab in fz.field.pads else net)
            a, b = sorted((a, b))
            todo.append({"net": net, "from": a, "to": b,
                         "length_mm": _mm(math.dist(_centre(fz.node(a)), _centre(fz.node(b))))})
        todo = sorted(todo, key=lambda e: (e["net"], e["from"], e["to"]))
    todo = [e for e in todo if e["net"] not in skip and (keep is None or e["net"] in keep)]
    island_via = {}
    for e in todo:
        for lab in (e["from"], e["to"]):
            if lab in fz.field.pads and lab not in island_via:
                island_via[lab] = _pad_has_via(fz, lab)
    edge_rows = [fz.edge_row(e) for e in todo]
    escapes = [fz.escape_row(lab, island_via[lab]) for lab in sorted(island_via)]
    for r in escapes:
        if not r["ok"]:
            r["blocker_keys"] = fz.keyed(r["blockers"])
    via_sites = [fz.via_sites_row(lab) for lab in sorted(island_via) if fz.field.pads[lab]["layer"] != "Multi-Layer"]
    gaps = fz.gap_rows(todo, length(gap_max, "gap_max"))
    fz.shared_gaps(edge_rows, length(gap_max, "gap_max"))
    summary = {"open_edges": len(edge_rows), "possible": sum(r["possible"] is True for r in edge_rows),
               "impossible": sum(r["possible"] is False for r in edge_rows),
               "unknown": sum(r["possible"] is None for r in edge_rows),
               "escapes_blocked": sum(not r["ok"] for r in escapes), "gaps_over": len(gaps),
               "shared_gap": sum(bool(r.get("shared_gap")) for r in edge_rows),
               "no_via_site": sum(r["count"] == 0 for r in via_sites),
               "layers": fz.layers, "grid_mm": _mm(fz.step), "margin_mm": _mm(fz.margin)}
    out = {"schema": SCHEMA, "advisory": True, "summary": summary, "edges": edge_rows, "escapes": escapes,
           "gaps": gaps, "via_sites": via_sites}
    out["report_sha256"] = hashlib.sha256(json.dumps(out, sort_keys=True).encode()).hexdigest()
    out["text"] = feasibility_text(out)
    return out


def _pad_has_via(fz: _Feas, lab: str) -> bool:
    """True when the pad's copper island (pad + its net's copper) holds a via or a through-hole pad."""
    p = fz.field.pads[lab]
    net = p["net"]
    members = fz.by_net.get(net, [])
    if not any(m["kind"] == "via" for m in members):
        return False
    from .resolve import member_items
    items = [dict(p, label=lab)] + member_items(net, members)
    seen, todo = {0}, [0]
    while todo:
        i = todo.pop()
        for j in range(len(items)):
            if j in seen:
                continue
            li, lj = items[i]["layer"], items[j]["layer"]
            if (li == lj or "Multi-Layer" in (li, lj)) and copper_check._gap(items[i], items[j])[0] <= 1000:
                seen.add(j); todo.append(j)
    return any(items[j]["layer"] == "Multi-Layer" for j in seen if j)


def feasibility_text(rep: dict[str, Any]) -> str:
    """Short fixed-order text table of a report (edges, then blocked escapes, then gaps over capacity)."""
    s = rep["summary"]
    out = [f"route feasibility (advisory): {s['open_edges']} open edges, {s['possible']} possible, "
           f"{s['impossible']} no, {s['unknown']} unknown; {s['escapes_blocked']} escapes blocked; "
           f"{s['gaps_over']} gaps over capacity"]
    for r in rep["edges"]:
        v = {True: "yes", False: "NO", None: "?"}[r["possible"]]
        tail = f" wall: {', '.join(r['wall'])}" if r.get("wall") else ""
        if r.get("wall_nets"):
            tail += f" (wall net{'s' if len(r['wall_nets']) > 1 else ''} {'+'.join(r['wall_nets'])})"
        out.append(f"  edge {r['net']} {r['from']}-{r['to']} {r['length_mm']}mm: {v}{tail}")
        for g in r.get("shared_gap") or ():
            out.append(f"    shared gap {g['layer']} {g['between'][0]} | {g['between'][1]} {g['gap_mm']}mm "
                       f"(fits {g['capacity']}) with {', '.join(g['with'])}: not both")
    for r in rep["escapes"]:
        if not r["ok"]:
            out.append(f"  escape {r['pad']} ({r['net']}, {r['layer']}): blocked by {', '.join(r['blockers'])}")
    for r in rep.get("via_sites") or ():
        if r["count"]:
            out.append(f"  via sites {r['pad']} ({r['net']}): {r['count']}, nearest {r['nearest_mm']} "
                       f"{r['nearest_dist_mm']}mm; {r['refused_count']} refused")
        else:
            top = ", ".join(list(r["refused_by"])[:3]) or "none in reach"
            out.append(f"  via sites {r['pad']} ({r['net']}): NONE within {r['reach_mm']}mm; refused by {top}")
    for r in rep["gaps"]:
        out.append(f"  gap {r['layer']} {r['between'][0]} | {r['between'][1]} {r['gap_mm']}mm: "
                   f"fits {r['capacity']}, needs {r['demand']} (over by {r['over']}): {', '.join(r['edges'])}")
    return "\n".join(out)



# ---------------------------------------------------------------- placement what-if (ROUTE-FEAS2, H223 part 2)
WHATIF_SCHEMA = "org.etch.placement-whatif"
DEFAULT_CROSSING_MM = 2.0  # one ratsnest crossing scores like 2 mm of ratsnest length


def _ref(lab: str) -> str:
    return lab.split(".", 1)[0]


def _whatif_input(msg: str) -> DesignError:
    return DesignError("ROUTE_WHATIF_INPUT", msg)


def _moves(moves: Iterable[Any], refs: set[str]) -> list[dict[str, Any]]:
    out = []
    for mv in moves:
        if not isinstance(mv, dict) or not isinstance(mv.get("ref"), str):
            raise _whatif_input(f"move {mv!r}: expected {{'ref': 'U1', 'dx_mm': 0, 'dy_mm': 0, 'rotate': 0}}")
        if mv["ref"] not in refs:
            raise _whatif_input(f"move {mv['ref']}: no pad of that part in the context")
        try:
            out.append({"ref": mv["ref"], "dx_mm": float(mv.get("dx_mm") or 0), "dy_mm": float(mv.get("dy_mm") or 0),
                        "rotate": float(mv.get("rotate") or 0) % 360})
        except (TypeError, ValueError) as exc:
            raise _whatif_input(f"move {mv['ref']}: dx_mm, dy_mm and rotate must be numbers ({exc})") from None
    return out


def _moved(ctx: dict[str, Any], moves: list[dict[str, Any]]) -> dict[str, Any]:
    """A copy of the context with each move applied to its part's pads: rotate (degrees, counter-clockwise) about
    the centre of the part's pad box, then offset. The input is never touched."""
    out = dict(ctx)
    pads = ctx["pads"]
    ix = {c: i for i, c in enumerate(pads["columns"])}
    rows = [list(r) for r in pads["rows"]]
    for mv in moves:
        mine = [r for r in rows if _ref(r[ix["pad"]]) == mv["ref"]]
        xs, ys = [float(r[ix["x"]]) for r in mine], [float(r[ix["y"]]) for r in mine]
        cx, cy = (min(xs) + max(xs)) / 2, (min(ys) + max(ys)) / 2
        t = math.radians(mv["rotate"])
        c, s = round(math.cos(t), 12), round(math.sin(t), 12)
        for r in mine:
            x, y = float(r[ix["x"]]) - cx, float(r[ix["y"]]) - cy
            r[ix["x"]] = round(cx + mv["dx_mm"] + x * c - y * s, 6)
            r[ix["y"]] = round(cy + mv["dy_mm"] + x * s + y * c, 6)
            if "rotation" in ix:
                r[ix["rotation"]] = round((float(r[ix["rotation"]] or 0) + mv["rotate"]) % 360, 6)
    out["pads"] = dict(pads, rows=rows)
    return out


def _state(ctx, copper, keep, skip, crossing_nm):
    """Ratsnest of one placement: open edges (the copper stays where it is: a moved pad leaves its copper behind),
    total length, crossings between lines of different nets, score = length + crossings x crossing cost."""
    fz = _Feas(ctx, copper, NM // 10, 0, 0, 0)
    edges = [e for e in _open_edges(fz.field, fz.by_net, keep) if e["net"] not in skip]
    lines = [(e["net"], _centre(fz.field.pads[e["from"]]), _centre(fz.field.pads[e["to"]])) for e in edges]
    crossings = sum(1 for i, (n, a, b) in enumerate(lines) for m, c, d in lines[i + 1:]
                    if n != m and _crosses(a, b, c, d))
    length = sum(math.dist(a, b) for _, a, b in lines)
    return fz, lines, {"edges": len(lines), "length_mm": _mm(length), "crossings": crossings,
                       "score": _mm(length + crossings * crossing_nm)}


def _seg_box(a, b, box) -> bool:
    """Liang-Barsky: does segment a-b touch the closed box (l, b, r, t)?"""
    t0, t1 = 0.0, 1.0
    dx, dy = b[0] - a[0], b[1] - a[1]
    for p, q in ((-dx, a[0] - box[0]), (dx, box[2] - a[0]), (-dy, a[1] - box[1]), (dy, box[3] - a[1])):
        if p == 0:
            if q < 0:
                return False
        else:
            r = q / p
            if p < 0:
                t0 = max(t0, r)
            else:
                t1 = min(t1, r)
            if t0 > t1:
                return False
    return True


def _congestion(lines, cell, origin, top):
    """Cells of ``cell`` size anchored at ``origin`` with the number of ratsnest lines through each (and their
    nets), busiest first, then by y, x; at most ``top`` cells."""
    count: dict[tuple[int, int], set] = {}
    for k, (net, a, b) in enumerate(lines):
        i0, i1 = sorted(math.floor((v - origin[0]) / cell) for v in (a[0], b[0]))
        j0, j1 = sorted(math.floor((v - origin[1]) / cell) for v in (a[1], b[1]))
        for i in range(i0, i1 + 1):
            for j in range(j0, j1 + 1):
                x, y = origin[0] + i * cell, origin[1] + j * cell
                if _seg_box(a, b, (x, y, x + cell, y + cell)):
                    count.setdefault((i, j), set()).add((k, net))
    rows = sorted(count.items(), key=lambda kv: (-len(kv[1]), kv[0][1], kv[0][0]))[:top]
    return [{"at_mm": [_mm(origin[0] + i * cell), _mm(origin[1] + j * cell)], "count": len(v),
             "nets": sorted({n for _, n in v})} for (i, j), v in rows]


def _overlaps(fz: _Feas, ref: str) -> list[dict[str, Any]]:
    """Pads of the moved part that touch another part's pad on a shared layer, or whose centre left the board."""
    f, out = fz.field, []
    mine = sorted(lab for lab in f.pads if _ref(lab) == ref)
    for lab in mine:
        p = f.pads[lab]
        c = _centre(p)
        if f.bounds and not (f.bounds[0] <= c[0] <= f.bounds[2] and f.bounds[1] <= c[1] <= f.bounds[3]):
            out.append({"pad": lab, "with": "board outline", "code": "ROUTE_WHATIF_OVERLAP"})
        for other, q in sorted(f.pads.items()):
            if _ref(other) == ref or not (p["layer"] == q["layer"] or "Multi-Layer" in (p["layer"], q["layer"])):
                continue
            if copper_check._gap(dict(p, label=lab), dict(q, label=other))[0] <= 0:
                out.append({"pad": lab, "with": other, "code": "ROUTE_WHATIF_OVERLAP"})
    return out


def _delta(before, after):
    d = {k: _mm(round((after[k] - before[k]) * NM)) for k in ("length_mm", "score")}
    d.update(edges=after["edges"] - before["edges"], crossings=after["crossings"] - before["crossings"])
    code = "ROUTE_WHATIF_GAIN" if d["score"] < -0.001 else "ROUTE_WHATIF_LOSS" if d["score"] > 0.001 \
        else "ROUTE_WHATIF_NEUTRAL"
    return d, code


def placement_whatif(context: dict[str, Any], copper: Iterable[dict[str, Any]] = (), *,
                     moves: Iterable[dict[str, Any]] = (), nets: Iterable[str] | None = None,
                     skip_nets: Iterable[str] = (), cell: Any = "2mm", crossing: Any = None, top: int = 20,
                     hint: bool = True) -> dict[str, Any]:
    """Placement what-if (owner H223 part 2): for each model-proposed move ``{"ref", "dx_mm", "dy_mm", "rotate"}``
    of one part, the ratsnest (open edges as in ``route_feasibility``) before / after: length, crossings between
    lines of different nets, a score (length + crossings x ``crossing``, default 2 mm; lower is better), the deltas
    with an advisory code (``ROUTE_WHATIF_GAIN`` / ``_LOSS`` / ``_NEUTRAL``), pads that land on another part or off
    the board (``ROUTE_WHATIF_OVERLAP``) and a best-of-4 rotation hint at the proposed spot (``hint_only``: it is
    never applied). ``congestion``: ratsnest lines per ``cell`` before (and after all moves together). Nothing is
    moved and nothing is chosen: no optimiser picks a placement. The copper stays where it is (a moved pad leaves
    its copper, whose nets then show more open edges); leave ``copper`` out for a pads-only ratsnest.
    ``DesignError`` ``ROUTE_WHATIF_INPUT`` only for bad input."""
    from .route import length
    ctx = context.get("result", context) if isinstance(context, dict) else None
    if not isinstance(ctx, dict) or not isinstance(ctx.get("pads"), dict) or "columns" not in ctx["pads"]:
        raise _whatif_input("placement_whatif needs a pcb.routing.context reply (pads, layers, rules, outline)")
    copper = list(copper)
    keep, skip = (None if nets is None else set(nets)), set(skip_nets)
    xnm = (length(crossing, "crossing") if crossing is not None else round(DEFAULT_CROSSING_MM * NM))
    cnm = length(cell, "cell")
    if cnm <= 0:
        raise _whatif_input("cell must be > 0")
    refs = {_ref(r["pad"]) for r in _rows(ctx["pads"])}
    todo = _moves(moves, refs)
    fz0, lines0, before = _state(ctx, copper, keep, skip, xnm)
    origin = fz0.field.bounds[:2] if fz0.field.bounds else (0, 0)

    def after(mvs):
        return _state(_moved(ctx, mvs), copper, keep, skip, xnm)
    rows = []
    for mv in todo:
        fz, _, st = after([mv])
        d, code = _delta(before, st)
        row = dict(mv, after=st, delta=d, code=code, overlaps=_overlaps(fz, mv["ref"]))
        if hint:
            scores = []
            for extra in (0, 90, 180, 270):
                rot = (mv["rotate"] + extra) % 360
                s = st if extra == 0 else after([dict(mv, rotate=rot)])[2]
                scores.append({"rotate": rot, "score": s["score"], "crossings": s["crossings"],
                               "length_mm": s["length_mm"]})
            best = min(scores, key=lambda r: (r["score"], (r["rotate"] - mv["rotate"]) % 360))
            row["rotation_hint"] = dict(best, hint_only=True, scores=scores)
        rows.append(row)
    congestion = {"cell_mm": _mm(cnm), "before": _congestion(lines0, cnm, origin, top)}
    out = {"schema": WHATIF_SCHEMA, "advisory": True, "before": before, "moves": rows,
           "crossing_mm": _mm(xnm), "congestion": congestion}
    if todo:
        _, lines1, st = after(todo)
        congestion["after"] = _congestion(lines1, cnm, origin, top)
        if len(todo) > 1:
            d, code = _delta(before, st)
            out["combined"] = {"after": st, "delta": d, "code": code}
    out["report_sha256"] = hashlib.sha256(json.dumps(out, sort_keys=True).encode()).hexdigest()
    out["text"] = whatif_text(out)
    return out


def whatif_text(rep: dict[str, Any]) -> str:
    """Short fixed-order text table of a what-if report."""
    b = rep["before"]
    out = [f"placement what-if (advisory): {b['edges']} open edges, {b['length_mm']}mm ratsnest, "
           f"{b['crossings']} crossings, score {b['score']} (crossing = {rep['crossing_mm']}mm)"]
    for m in rep["moves"]:
        d, a = m["delta"], m["after"]
        line = (f"  move {m['ref']} dx {m['dx_mm']} dy {m['dy_mm']} rot {m['rotate']:g}: length {d['length_mm']:+}mm, "
                f"crossings {d['crossings']:+} ({a['crossings']}), score {d['score']:+} {m['code'][13:]}")
        h = m.get("rotation_hint")
        if h and h["rotate"] != m["rotate"]:
            line += f"; hint rot {h['rotate']:g} score {h['score']} ({h['crossings']} crossings)"
        out.append(line)
        for o in m["overlaps"]:
            out.append(f"    overlap {o['pad']} on {o['with']}")
    if "combined" in rep:
        c = rep["combined"]
        out.append(f"  all moves: score {c['delta']['score']:+}, crossings {c['delta']['crossings']:+} "
                   f"{c['code'][13:]}")
    cg = rep["congestion"]
    for key in ("before", "after"):
        if cg.get(key):
            cells = ", ".join(f"({c['at_mm'][0]},{c['at_mm'][1]})={c['count']}" for c in cg[key][:8])
            out.append(f"  congestion {key} ({cg['cell_mm']}mm cells, busiest): {cells}")
    return "\n".join(out)


__all__ = ["route_feasibility", "feasibility_text", "placement_whatif", "whatif_text"]
