#!/usr/bin/env python3
"""Grid maze router for the mixed-signal test board: writes the `routing` block of MixSig4L.board.json.

etch has no autorouter or interactive-routing action, so the routes are computed here and applied with
pcb.routing.topology.apply like any hand-drawn route set. Model: 0.05 mm grid, Top and Bottom signal layers, through
vias 0.6/0.3 mm, GND and +3V3 on the internal planes (each SMD pad of those nets gets a short fanout track and a via;
through-hole pads connect to the planes directly). Copper of other nets keeps the board clearance plus a margin;
paths are A* searches (8 directions, via cost) grown into a tree per net.
"""
import heapq
import json
import math
import sys
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parents[1]
EX = ROOT / "examples/test-boards/mixsig-4l"
sys.path.insert(0, str(ROOT / "scripts"))
import generate_mixsig_board as g  # noqa: E402
from generate_mixsig_library import LINKS  # noqa: E402

G = 0.05
NX, NY = int(g.W / G) + 1, int(g.H / G) + 1
CLR = 0.15 + 0.03
VIA_D, VIA_H = 0.6, 0.3
WIDTH = {"VBUS": 0.4, "SW": 0.4, "+3V3A": 0.25}
PLANE = {"GND", "+3V3"}
EDGE = 0.6


def mm(v):
    return float(str(v).replace("mm", ""))


def pads():
    """Every placed pad: (ref, pad, net, layers, x0, y0, x1, y1) in board mm."""
    book_nets = {}
    import runpy
    import tempfile
    with tempfile.NamedTemporaryFile("w+", suffix=".json") as tmp:
        argv, sys.argv = sys.argv, ["x", tmp.name, "sha256:x"]
        try:
            import contextlib, io
            with contextlib.redirect_stdout(io.StringIO()):
                runpy.run_path(str(ROOT / "scripts/generate_mixsig_book.py"), run_name="__main__")
        finally:
            sys.argv = argv
        book = json.load(open(tmp.name))
    lib_of = {}
    for o in book["objects"] + [x for c in book["children"] for x in c["objects"]]:
        if o["kind"] == "symbol":
            lib_of[o["designator"]] = o["lib_ref"]
    for n in book["expected_netlist"]:
        for m in n["members"]:
            ref, pin = m.split("::")[1].split(".", 1)
            book_nets[(ref, pin)] = n["net"]
    fps = {r["name"]: r for r in json.loads((EX / "MixSigFootprints.desired.json").read_text())["resources"]}
    out = []
    for ref, (x0, y0, rot) in g.PLACE.items():
        fp_name, pin_map = LINKS[lib_of[ref]]
        p2pad = {}
        for item in pin_map.strip("()").split("),("):
            a, b = item.split(":")
            p2pad.setdefault(b, a)
        c, s = round(math.cos(math.radians(rot))), round(math.sin(math.radians(rot)))
        for p in fps[fp_name]["spec"]["primitives"]:
            if p["kind"] != "pad":
                continue
            px, py, sx, sy = mm(p["x"]), mm(p["y"]), mm(p["x_size"]), mm(p["y_size"])
            X, Y = x0 + px * c - py * s, y0 + px * s + py * c
            if (rot + float(p.get("rotation_deg", 0) or 0)) % 180:   # IPC wizard lands carry their own 90 degree rotation
                sx, sy = sy, sx
            if not p.get("plated", True):
                net = None
            else:
                pin = p2pad.get(p["designator"])
                net = book_nets.get((ref, pin)) if pin else None
                if net and net.startswith("Net"):
                    net = None
            layers = (0, 1) if p["layer"] == "Multi-Layer" else (0,)
            out.append((ref, p["designator"], net, layers, X - sx / 2, Y - sy / 2, X + sx / 2, Y + sy / 2))
    return out


def cell(v):
    return int(round(v / G))


def disk(r):
    k = int(math.ceil(r / G))
    return [(dx, dy) for dx in range(-k, k + 1) for dy in range(-k, k + 1) if (dx * dx + dy * dy) * G * G <= r * r]


def dilate(mask, r):
    out = np.zeros_like(mask)
    for dx, dy in disk(r):
        out |= np.roll(np.roll(mask, dx, 0), dy, 1)
    return out


class Board:
    def __init__(self, pad_list):
        self.netid = {}
        self.cu = [np.zeros((NX, NY), np.int16) for _ in range(2)]   # 0 free, -1 unconnectable, k = net id
        self.smd = np.zeros((NX, NY), bool)
        self.pads = pad_list
        for ref, des, net, layers, x0, y0, x1, y1 in pad_list:
            k = self.nid(net)
            a, c = int(math.ceil(x0 / G - 1e-6)), int(math.floor(x1 / G + 1e-6)) + 1
            d, e = int(math.ceil(y0 / G - 1e-6)), int(math.floor(y1 / G + 1e-6)) + 1
            for L in layers:
                self.cu[L][a:c, d:e] = k
            if layers == (0,):
                self.smd[a:c, d:e] = True
        e = cell(EDGE)
        self.edge = np.ones((NX, NY), bool)
        self.edge[e:NX - e, e:NY - e] = False
        self.routes, self.vias = [], []

    def nid(self, net):
        if net is None:
            return -1
        return self.netid.setdefault(net, len(self.netid) + 1)

    def blocked(self, net, w):
        k = self.nid(net)
        return [dilate((c != 0) & (c != k), w / 2 + CLR) | self.edge for c in self.cu]

    def via_ok(self, net, blk_via):
        return blk_via

    def via_block(self, net):
        k = self.nid(net)
        other = (self.cu[0] != 0) & (self.cu[0] != k) | (self.cu[1] != 0) & (self.cu[1] != k)
        return dilate(other, VIA_D / 2 + CLR) | dilate(self.smd, VIA_D / 2 + 0.05) | dilate(self.edge, VIA_D / 2)

    def paint(self, net, path, w):
        k = self.nid(net)
        for L in (0, 1):
            m = np.zeros((NX, NY), bool)
            for (x, y, l) in path:
                if l == L:
                    m[x, y] = True
            if m.any():
                d = dilate(m, w / 2)
                self.cu[L][d & (self.cu[L] == 0)] = k

    def paint_via(self, net, x, y):
        k = self.nid(net)
        for L in (0, 1):
            m = np.zeros((NX, NY), bool)
            m[x, y] = True
            d = dilate(m, VIA_D / 2)
            self.cu[L][d & (self.cu[L] == 0)] = k


def astar(starts, goal, blk, vblk, box, via_cost=25.0):
    x0, y0, x1, y1 = box
    openq, best, prev = [], {}, {}
    for s in starts:
        best[s] = 0.0
        heapq.heappush(openq, (0.0, s))
    gx = np.array([p[0] for p in goal]); gy = np.array([p[1] for p in goal])
    gset = goal
    cx, cy = gx.mean(), gy.mean()
    moves = [(1, 0, 1.0), (-1, 0, 1.0), (0, 1, 1.0), (0, -1, 1.0), (1, 1, 1.414), (1, -1, 1.414), (-1, 1, 1.414), (-1, -1, 1.414)]
    n = 0
    while openq:
        f, cur = heapq.heappop(openq)
        if cur in gset:
            path = [cur]
            while path[-1] in prev:
                path.append(prev[path[-1]])
            return path[::-1]
        n += 1
        if n > 1500000:
            return None
        x, y, L = cur
        g0 = best[cur]
        nbrs = [(x + dx, y + dy, L, c) for dx, dy, c in moves]
        if not vblk[x, y]:
            nbrs.append((x, y, 1 - L, via_cost))
        for nx_, ny_, nl, c in nbrs:
            if not (x0 <= nx_ <= x1 and y0 <= ny_ <= y1) or blk[nl][nx_, ny_]:
                continue
            ng = g0 + c + (0.3 if nl == 1 else 0.0)
            nxt = (nx_, ny_, nl)
            if ng < best.get(nxt, 1e18):
                best[nxt] = ng
                prev[nxt] = cur
                h = math.hypot(nx_ - cx, ny_ - cy) * 0.9
                heapq.heappush(openq, (ng + h, nxt))
    return None


def pad_cells(p):
    _, _, _, layers, x0, y0, x1, y1 = p
    cx, cy = cell((x0 + x1) / 2), cell((y0 + y1) / 2)
    return {(cx, cy, L) for L in layers}


def segments(path):
    """Collapse a cell path into straight runs per layer; via where the layer changes."""
    segs, vias = [], []
    run = [path[0]]
    for a, b in zip(path, path[1:]):
        if a[2] != b[2]:
            segs.append((run[0], run[-1], a[2])) if len(run) > 1 else None
            vias.append((a[0], a[1]))
            run = [b]
            continue
        if len(run) >= 2:
            d0 = (run[-1][0] - run[-2][0], run[-1][1] - run[-2][1])
            if (b[0] - a[0], b[1] - a[1]) != d0:
                segs.append((run[0], run[-1], a[2]))
                run = [a]
        run.append(b)
    if len(run) > 1:
        segs.append((run[0], run[-1], run[0][2]))
    return segs, vias


def main():
    pl = pads()
    b = Board(pl)
    by_net = {}
    for p in pl:
        if p[2]:
            by_net.setdefault(p[2], []).append(p)
    report = {"unrouted": [], "fanouts": 0}
    rows = []

    def emit(net, path, w):
        segs, vias = segments(path)
        for a, c, L in segs:
            rows.append(("track", net, L, a[0] * G, a[1] * G, c[0] * G, c[1] * G, w))
        for x, y in vias:
            rows.append(("via", net, 0, x * G, y * G))
            b.paint_via(net, x, y)
        b.paint(net, path, w)

    # 1. plane fanouts: SMD pads of GND and +3V3 get a short track to a via
    for net in sorted(PLANE):
        w = 0.25
        for p in by_net.get(net, []):
            if p[3] != (0,):
                continue
            blk, vb = b.blocked(net, w), b.via_block(net)
            s = pad_cells(p)
            cx, cy = next(iter(s))[:2]
            r = cell(3.0)
            goal = {(x, y, 1) for x in range(max(cx - r, 0), min(cx + r, NX)) for y in range(max(cy - r, 0), min(cy + r, NY))
                    if not vb[x, y] and not blk[1][x, y]}
            if not goal:
                report["unrouted"].append(f"{net}:{p[0]}.{p[1]}"); continue
            path = astar(s, goal, blk, vb, (cx - r, cy - r, cx + r, cy + r), via_cost=2.0)
            if not path:
                report["unrouted"].append(f"{net}:{p[0]}.{p[1]}"); continue
            path = [q for q in path if q[2] == 0] + [(path[-1][0], path[-1][1], 1)]
            emit(net, path, w)
            report["fanouts"] += 1
    # 2. signal nets, shortest first
    def span(n):
        xs = [(p[4] + p[6]) / 2 for p in by_net[n]]; ys = [(p[5] + p[7]) / 2 for p in by_net[n]]
        return max(xs) - min(xs) + max(ys) - min(ys)
    FIRST = ["ETH_INT", "ETH_RST", "SPI_MISO", "SWDIO", "ETH_CS", "SPI_SCK", "SPI_MOSI"]  # nets that the span order left boxed in
    order = sorted((n for n in by_net if n not in PLANE and len(by_net[n]) > 1), key=lambda n: (FIRST.index(n) if n in FIRST else 99, span(n)))
    for net in order:
        w = WIDTH.get(net, 0.2)
        blk, vb = b.blocked(net, w), b.via_block(net)
        ps = sorted(by_net[net], key=lambda p: (p[4], p[5]))
        tree = set(pad_cells(ps[0]))
        rest = ps[1:]
        while rest:
            tx = np.mean([q[0] for q in tree]); ty = np.mean([q[1] for q in tree])
            rest.sort(key=lambda p: math.hypot(cell(p[4]) - tx, cell(p[5]) - ty))
            p = rest.pop(0)
            xs = [q[0] for q in tree] + [cell(p[4]), cell(p[6])]; ys = [q[1] for q in tree] + [cell(p[5]), cell(p[7])]
            m = cell(8.0)
            box = (max(min(xs) - m, 0), max(min(ys) - m, 0), min(max(xs) + m, NX - 1), min(max(ys) + m, NY - 1))
            path = astar(pad_cells(p), tree, blk, vb, box)
            if not path:
                report["unrouted"].append(f"{net}:{p[0]}.{p[1]}"); continue
            emit(net, path, w)
            tree |= set(path)
            blk, vb = b.blocked(net, w), b.via_block(net)
    # 3. rows -> etch routes
    routes, seen = [], set()
    for i, r in enumerate(rows):
        key = (r[0], r[1], r[2], *sorted([tuple(r[3:5]), tuple(r[5:7])])) if r[0] == "track" else r[:2] + tuple(r[3:5])
        if key in seen or (r[0] == "track" and r[3:5] == r[5:7]):
            continue   # the same segment twice (tree paths overlap) or a zero-length run
        seen.add(key)
        if r[0] == "track":
            _, net, L, x0, y0, x1, y1, w = r
            routes.append({"id": f"r{i}", "family": "track", "properties": {
                "layer": "Top Layer" if L == 0 else "Bottom Layer", "net_name": net, "start_nm": [g.nm(x0), g.nm(y0)],
                "end_nm": [g.nm(x1), g.nm(y1)], "width_nm": g.nm(w), "locked": False}})
        else:
            _, net, _, x, y = r
            routes.append({"id": f"v{i}", "family": "via", "properties": {
                "net_name": net, "at_nm": [g.nm(x), g.nm(y)], "diameter_nm": g.nm(VIA_D), "hole_diameter_nm": g.nm(VIA_H),
                "start_layer": "Top Layer", "stop_layer": "Bottom Layer", "locked": False}})
    # pcb.routing.topology.apply keeps each route in a 16-bit ownership slot hashed from (prefix, id); with 1500+
    # routes some ids collide (DUPLICATE_ROUTE_OWNERSHIP), so ids are chosen to land in free slots.
    import hashlib
    used_slots = set()
    for route in routes:
        base, k = route["id"], 0
        while True:
            rid = base if k == 0 else f"{base}-{k}"
            item = int.from_bytes(hashlib.sha256(("pcb-topology-item:mixsig\n" + rid).encode()).digest()[:2], "little") or 1
            if item not in used_slots:
                used_slots.add(item); route["id"] = rid; break
            k += 1
    bd = json.loads((EX / "MixSig4L.board.json").read_text())
    bd["routing"] = {"managed_prefix": "mixsig", "routes": routes}
    (EX / "MixSig4L.board.json").write_text(json.dumps(bd, indent=1))
    report.update(tracks=sum(r[0] == "track" for r in rows), vias=sum(r[0] == "via" for r in rows), nets=len(order))
    print(json.dumps(report))


if __name__ == "__main__":
    main()
