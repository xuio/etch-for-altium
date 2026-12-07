#!/usr/bin/env python3
"""Public demo PcbLib bundle (examples/demo-usb-ldo/EtchDemoFootprints.desired.json) and its 3D bodies.

Lands follow IPC-7351B at density level N (nominal): toe/heel/side fillet goals, RMS tolerance stacking,
fabrication tolerance F = 0.05 mm, placement tolerance P = 0.025 mm, Z rounded up, G rounded down and X rounded
up to 0.05 mm, courtyard 0.25 mm around land and body on a 0.05 mm grid. Package dimensions (min/max) are the
JEDEC/maker outline values written in each call below. The 3D bodies are multi-solid models built here from
those datasheet dimensions and written as STEP files (no downloaded models): separate coloured solids for the
body, the leads or terminations, contacts and markings, with the package's standoff.

Layers: copper Top Layer / Multi-Layer, silk Top Overlay, courtyard Mechanical 15, 3D body Mechanical 13.
Silk never comes closer than 0.15 mm to copper (checked before the bundle is written). The footprints carry no
.Designator string: the placed component's own designator is the only reference text on the board silk (a second
copy in the footprint doubles every reference and collides with it).
"""
from __future__ import annotations

import json
import math
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "src"))
from etch_for_altium.library_state import semantic_step_hash  # noqa: E402

OUT = ROOT / "examples/demo-usb-ldo"
F, P = 0.05, 0.025          # fabrication and placement tolerance, mm
COURTYARD = 0.25            # density N courtyard excess
SILK_W, SILK_GAP, CY_W = 0.15, 0.15, 0.05
# IPC-7351B fillet goals, density N: (toe, heel, side)
CHIP_N = (0.35, 0.0, 0.0)          # rectangular end-cap chips 1608 and larger
GULL_N = (0.35, 0.35, 0.03)        # gull-wing leads, pitch > 0.625 mm
BLACK, GREY, TIN, WHITE_DIFF, GREEN = (40, 40, 40), (150, 150, 150), (200, 200, 205), (235, 235, 225), (60, 200, 80)
BEIGE, GOLD = (215, 200, 160), (212, 175, 55)


def up(v: float) -> float: return round(math.ceil(round(v / 0.05, 6)) * 0.05, 4)
def down(v: float) -> float: return round(math.floor(round(v / 0.05, 6)) * 0.05, 4)
def rms(*t: float) -> float: return math.sqrt(sum(x * x for x in t))


def ipc_two_terminal_or_gull(L, T, W, goals):
    """IPC-7351B land: L = toe-to-toe span, T = terminal/foot length, W = width, each (min, max) in mm.
    Returns (pad length, pad width, pad centre distance from the package centre)."""
    jt, jh, js = goals
    cl, ct, cw = L[1] - L[0], T[1] - T[0], W[1] - W[0]
    smin, smax = L[0] - 2 * T[1], L[1] - 2 * T[0]
    stol_rms = rms(cl, ct, ct)
    smax_rms = smax - ((smax - smin) - stol_rms) / 2
    z = up(L[0] + 2 * jt + rms(cl, F, P))
    g = down(smax_rms - 2 * jh - rms(stol_rms, F, P))
    x = up(W[0] + 2 * js + rms(cw, F, P))
    return round((z - g) / 2, 4), round(x, 4), round((z + g) / 4, 4)


# ------------------------------------------------------------------ STEP (boxes)
class Step:
    """Minimal AP214 STEP writer: a list of coloured axis-aligned boxes, one product."""

    def __init__(self, name: str):
        self.name, self.lines, self.n, self.solids = name, [], 0, []

    def add(self, text: str) -> int:
        self.n += 1
        self.lines.append(f"#{self.n}={text};")
        return self.n

    def box(self, x0, y0, z0, x1, y1, z1, rgb):
        self.hexa([((x0, x1)[i & 1], (y0, y1)[(i >> 1) & 1], (z0, z1)[(i >> 2) & 1]) for i in range(8)], rgb)

    def hexa(self, c8, rgb):
        """One convex six-faced solid with planar faces. c8[i] is the corner with bits (i & 1, i >> 1 & 1, i >> 2 & 1)
        on its three edge directions (a box, or a ring segment of a swept outline). Each face is oriented outward."""
        pts = [self.add(f"CARTESIAN_POINT('',({x:.4f},{y:.4f},{z:.4f}))") for x, y, z in c8]
        verts = [self.add(f"VERTEX_POINT('',#{p})") for p in pts]
        mid = [sum(q[k] for q in c8) / 8 for k in range(3)]
        edges: dict[tuple[int, int], int] = {}

        def sub(a, b): return [a[k] - b[k] for k in range(3)]

        def unit(v):
            n = math.sqrt(sum(x * x for x in v)); return [x / n for x in v]

        def edge(a, b):
            key = (min(a, b), max(a, b))
            if key not in edges:
                s, e = key
                d = sub(c8[e], c8[s]); length = math.sqrt(sum(v * v for v in d))
                dr = self.add("DIRECTION('',(%s))" % ",".join(f"{v / length:.6f}" for v in d))
                vec = self.add(f"VECTOR('',#{dr},{length:.4f})")
                line = self.add(f"LINE('',#{pts[s]},#{vec})")
                edges[key] = self.add(f"EDGE_CURVE('',#{verts[s]},#{verts[e]},#{line},.T.)")
            return self.add(f"ORIENTED_EDGE('',*,*,#{edges[key]},{'.T.' if a < b else '.F.'})")

        faces = []
        for axis in range(3):
            u, v = (axis + 1) % 3, (axis + 2) % 3
            for side in (0, 1):
                corners = [(side << axis) | (a << u) | (b << v) for a, b in ((0, 0), (1, 0), (1, 1), (0, 1))]
                p0, p1, p3 = c8[corners[0]], c8[corners[1]], c8[corners[3]]
                e1, e2 = sub(p1, p0), sub(p3, p0)
                normal = unit([e1[1] * e2[2] - e1[2] * e2[1], e1[2] * e2[0] - e1[0] * e2[2], e1[0] * e2[1] - e1[1] * e2[0]])
                centre = [sum(c8[k][j] for k in corners) / 4 for j in range(3)]
                if sum(n * d for n, d in zip(normal, sub(centre, mid))) < 0:   # loop counter-clockwise seen from outside
                    corners = [corners[0]] + corners[:0:-1]; normal = [-x for x in normal]; e1 = e2
                oes = [edge(corners[k], corners[(k + 1) % 4]) for k in range(4)]
                loop = self.add("EDGE_LOOP('',(%s))" % ",".join(f"#{o}" for o in oes))
                bound = self.add(f"FACE_OUTER_BOUND('',#{loop},.T.)")
                n_d = self.add("DIRECTION('',(%s))" % ",".join(f"{x:.6f}" for x in normal))
                r_d = self.add("DIRECTION('',(%s))" % ",".join(f"{x:.6f}" for x in unit(e1)))
                ax = self.add(f"AXIS2_PLACEMENT_3D('',#{pts[corners[0]]},#{n_d},#{r_d})")
                plane = self.add(f"PLANE('',#{ax})")
                faces.append(self.add(f"ADVANCED_FACE('',(#{bound}),#{plane},.T.)"))
        shell = self.add("CLOSED_SHELL('',(%s))" % ",".join(f"#{f_}" for f_ in faces))
        self.solids.append((self.add(f"MANIFOLD_SOLID_BREP('{self.name}',#{shell})"), rgb))

    def ring_y(self, outer, inner, y0, y1, rgb):
        """A tube along Y: closed outlines `outer` and `inner` (matching (x, z) point lists) swept from y0 to y1,
        written as one convex segment per outline edge."""
        n = len(outer)
        for i in range(n):
            j = (i + 1) % n
            quad = (outer[i], outer[j], inner[i], inner[j])
            self.hexa([(quad[(k & 1) | ((k >> 2 & 1) << 1)][0], (y0, y1)[k >> 1 & 1], quad[(k & 1) | ((k >> 2 & 1) << 1)][1])
                       for k in range(8)], rgb)

    def post_z(self, x, y, d, z0, z1, rgb, sides=8):
        """A round post (regular polygon prism along Z), written as a fan of convex wedges around its axis."""
        r = d / 2 / math.cos(math.pi / sides)
        ring = [(x + r * math.cos(2 * math.pi * (k + 0.5) / sides), y + r * math.sin(2 * math.pi * (k + 0.5) / sides)) for k in range(sides)]
        for k in range(0, sides, 2):
            a, b, c = ring[k], ring[(k + 1) % sides], ring[(k + 2) % sides]
            quad = ((x, y), a, c, b)   # centre, a, c, b: a convex kite (two neighbouring wedges)
            self.hexa([(quad[(i & 1) | ((i >> 1 & 1) << 1)][0], quad[(i & 1) | ((i >> 1 & 1) << 1)][1], (z0, z1)[i >> 2 & 1])
                       for i in range(8)], rgb)

    def text(self) -> str:
        a = self.add
        ctx_app = a("APPLICATION_CONTEXT('core data for automotive mechanical design processes')")
        a(f"APPLICATION_PROTOCOL_DEFINITION('international standard','automotive_design',2000,#{ctx_app})")
        mctx = a(f"PRODUCT_CONTEXT('',#{ctx_app},'mechanical')")
        prod = a(f"PRODUCT('{self.name}','{self.name}','',(#{mctx}))")
        a(f"PRODUCT_RELATED_PRODUCT_CATEGORY('part',$,(#{prod}))")
        form = a(f"PRODUCT_DEFINITION_FORMATION('','',#{prod})")
        dctx = a(f"PRODUCT_DEFINITION_CONTEXT('part definition',#{ctx_app},'design')")
        pdef = a(f"PRODUCT_DEFINITION('design','',#{form},#{dctx})")
        pds = a(f"PRODUCT_DEFINITION_SHAPE('','',#{pdef})")
        mm = a("(LENGTH_UNIT()NAMED_UNIT(*)SI_UNIT(.MILLI.,.METRE.))")
        rad = a("(NAMED_UNIT(*)PLANE_ANGLE_UNIT()SI_UNIT($,.RADIAN.))")
        sr = a("(NAMED_UNIT(*)SI_UNIT($,.STERADIAN.)SOLID_ANGLE_UNIT())")
        unc = a(f"UNCERTAINTY_MEASURE_WITH_UNIT(LENGTH_MEASURE(1.E-07),#{mm},'distance_accuracy_value','confusion accuracy')")
        gctx = a(f"(GEOMETRIC_REPRESENTATION_CONTEXT(3)GLOBAL_UNCERTAINTY_ASSIGNED_CONTEXT((#{unc}))"
                 f"GLOBAL_UNIT_ASSIGNED_CONTEXT((#{mm},#{rad},#{sr}))REPRESENTATION_CONTEXT('Context #1','3D Context with UNIT and UNCERTAINTY'))")
        o = a("CARTESIAN_POINT('',(0.,0.,0.))"); z = a("DIRECTION('',(0.,0.,1.))"); x = a("DIRECTION('',(1.,0.,0.))")
        origin = a(f"AXIS2_PLACEMENT_3D('',#{o},#{z},#{x})")
        rep = a("ADVANCED_BREP_SHAPE_REPRESENTATION('%s',(#%d,%s),#%d)" % (
            self.name, origin, ",".join(f"#{s}" for s, _ in self.solids), gctx))
        a(f"SHAPE_DEFINITION_REPRESENTATION(#{pds},#{rep})")
        styled = []
        for solid, rgb in self.solids:
            col = a("COLOUR_RGB('',%.4f,%.4f,%.4f)" % tuple(v / 255 for v in rgb))
            fasc = a(f"FILL_AREA_STYLE_COLOUR('',#{col})")
            fas = a(f"FILL_AREA_STYLE('',(#{fasc}))")
            ssfa = a(f"SURFACE_STYLE_FILL_AREA(#{fas})")
            sss = a(f"SURFACE_SIDE_STYLE('',(#{ssfa}))")
            ssu = a(f"SURFACE_STYLE_USAGE(.BOTH.,#{sss})")
            psa = a(f"PRESENTATION_STYLE_ASSIGNMENT((#{ssu}))")
            styled.append(a(f"STYLED_ITEM('color',(#{psa}),#{solid})"))
        a("MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION('',(%s),#%d)" % (",".join(f"#{s}" for s in styled), gctx))
        head = ("ISO-10303-21;\nHEADER;\nFILE_DESCRIPTION(('etch demo body'),'2;1');\n"
                f"FILE_NAME('{self.name}.step','2026-01-01T00:00:00',('etch'),(''),'etch','etch','');\n"
                "FILE_SCHEMA(('AUTOMOTIVE_DESIGN { 1 0 10303 214 1 1 1 1 }'));\nENDSEC;\nDATA;\n")
        return head + "\n".join(self.lines) + "\nENDSEC;\nEND-ISO-10303-21;\n"


# ------------------------------------------------------------------ footprint primitives
def mm(v: float) -> str:
    s = f"{v:.4f}".rstrip("0").rstrip(".")
    return ("0" if s in ("-0", "") else s) + "mm"


class Footprint:
    def __init__(self, name: str, description: str):
        self.name, self.description, self.prims, self.pads, self.silk, self.extent = name, description, [], [], [], []
        self.step = Step(name)
        self.height, self.own_courtyard, self.model_file = 0.0, False, None

    def smd(self, des, x, y, sx, sy, shape="rectangular", radius=0.25):
        # Rectangular lands: a rounded-rectangle pad reads back in Top-Middle-Bottom mode and fails the
        # apply read-back check (finding F38); switch to shape="rounded" once that is fixed.
        p = {"kind": "pad", "designator": des, "layer": "Top Layer", "x": mm(x), "y": mm(y), "x_size": mm(sx), "y_size": mm(sy),
             "shape": "roundedrectangular" if shape == "rounded" else shape, "plated": True}
        if shape == "rounded":
            p["corner_radius"] = mm(round(radius * min(sx, sy), 4))   # IPC-7351B: 25 % of the smaller side
        self.prims.append(p); self.pads.append((x - sx / 2, y - sy / 2, x + sx / 2, y + sy / 2)); self.extent.append(self.pads[-1])

    def tht(self, des, x, y, size, hole, shape="round", slot=None):
        p = {"kind": "pad", "designator": des, "layer": "Multi-Layer", "x": mm(x), "y": mm(y), "plated": True,
             "x_size": mm(size[0]), "y_size": mm(size[1]), "shape": shape, "hole_size": mm(hole)}
        if slot:
            p.update({"hole_type": "Slot", "hole_width": mm(slot), "hole_rotation_deg": "90" if size[1] > size[0] else "0"})
        self.prims.append(p); self.pads.append((x - size[0] / 2, y - size[1] / 2, x + size[0] / 2, y + size[1] / 2)); self.extent.append(self.pads[-1])

    def npth(self, x, y, hole):
        self.prims.append({"kind": "pad", "designator": "NP", "layer": "Multi-Layer", "x": mm(x), "y": mm(y), "plated": False,
                           "x_size": mm(hole), "y_size": mm(hole), "shape": "round", "hole_size": mm(hole)})
        self.pads.append((x - hole / 2, y - hole / 2, x + hole / 2, y + hole / 2))

    def line(self, x1, y1, x2, y2, width=SILK_W):
        x1, y1, x2, y2 = self.track("Top Overlay", x1, y1, x2, y2, width)
        self.silk.append(("line", x1, y1, x2, y2, width))

    def track(self, layer, x1, y1, x2, y2, width):
        if (x1, y1) > (x2, y2):  # Altium stores a track with its lower end first
            x1, y1, x2, y2 = x2, y2, x1, y1
        self.prims.append({"kind": "track", "layer": layer, "x1": mm(x1), "y1": mm(y1), "x2": mm(x2), "y2": mm(y2), "width": mm(width)})
        return x1, y1, x2, y2

    def rect(self, layer, x0, y0, x1, y1, width):
        for a in ((x0, y0, x1, y0), (x1, y0, x1, y1), (x1, y1, x0, y1), (x0, y1, x0, y0)):
            self.track(layer, *a, width)

    def dot(self, x, y, r=0.1):
        self.prims.append({"kind": "arc", "layer": "Top Overlay", "center_x": mm(x), "center_y": mm(y), "radius": mm(r / 2),
                           "width": mm(r), "start_deg": "0", "end_deg": "360"})
        self.silk.append(("dot", x, y, r))

    def body(self, x0, y0, x1, y1, z0, z1, rgb, outline=True):
        self.step.box(x0, y0, z0, x1, y1, z1, rgb)
        self.height = max(self.height, z1)
        if outline:
            self.extent.append((x0, y0, x1, y1))

    def finish(self, courtyard=True) -> tuple[dict, str]:
        if courtyard:
            xs0, ys0, xs1, ys1 = zip(*self.extent)
            b = [down(min(xs0) - COURTYARD), down(min(ys0) - COURTYARD), up(max(xs1) + COURTYARD), up(max(ys1) + COURTYARD)]
            self.rect("Mechanical 15", *b, CY_W)
        text = self.model_file.read_text(encoding="utf-8") if self.model_file else self.step.text()
        sha = semantic_step_hash(text).split(":")[-1]
        self.prims.append({"kind": "component-body", "layer": "Mechanical 13", "model_sha256": sha,
                           "overall_height": mm(self.height), "color_3d": "#808080"})
        self.check()
        return {"address": "pcblib.footprint." + self.name.lower(), "kind": "footprint", "name": self.name,
                "spec": {"description": self.description, "primitives": self.prims}}, text

    def check(self):
        """Silk at least SILK_GAP from every pad (copper edge to silk edge)."""
        for s in self.silk:
            for (x0, y0, x1, y1) in self.pads:
                if s[0] == "line":
                    _, ax, ay, bx, by, w = s
                    d = min(_seg_box(ax + (bx - ax) * t / 20, ay + (by - ay) * t / 20, x0, y0, x1, y1) for t in range(21)) - w / 2
                else:
                    d = _seg_box(s[1], s[2], x0, y0, x1, y1) - s[3]
                if d < SILK_GAP - 1e-6:
                    raise SystemExit(f"{self.name}: silk {s} is {d:.3f} mm from a pad (< {SILK_GAP})")


def _seg_box(x, y, x0, y0, x1, y1):
    return math.hypot(max(x0 - x, 0, x - x1), max(y0 - y, 0, y - y1))


# ------------------------------------------------------------------ the nine footprints
def chip(name, desc, L, W, T, H, body_rgb, term_rgb, pads=("1", "2"), polarity=False, top_rgb=None):
    length, width, c = ipc_two_terminal_or_gull(L, T, W, CHIP_N)
    fp = Footprint(name, desc)
    fp.smd(pads[0], -c, 0, length, width); fp.smd(pads[1], c, 0, length, width)
    l, w, t = (L[0] + L[1]) / 2, (W[0] + W[1]) / 2, (T[0] + T[1]) / 2
    fp.body(-l / 2 + t, -w / 2, l / 2 - t, w / 2, 0, H - (0.05 if top_rgb else 0), body_rgb)
    if top_rgb:  # resistor overcoat / LED lens as its own solid
        fp.body(-l / 2 + t, -w / 2 + 0.05, l / 2 - t, w / 2 - 0.05, H - 0.05, H, top_rgb, outline=False)
    fp.body(-l / 2, -w / 2, -l / 2 + t, w / 2, 0, H, term_rgb); fp.body(l / 2 - t, -w / 2, l / 2, w / 2, 0, H, term_rgb)
    if polarity:  # cathode bar outside the land, on the pad-1 (cathode) side
        x = -c - length / 2 - SILK_GAP - SILK_W / 2 - 0.05
        fp.line(x, -width / 2, x, width / 2)
    return fp


def passive_0603(name, desc, H, model):
    """0603 chip resistor or capacitor on a hand-drawn land pattern (IPC-7351B nominal density): 0.9 x 1.0 mm lands
    at +-0.8 mm, two short silk ticks at the body edge between the lands, the courtyard (3.0 x 1.5 mm) with a centre
    cross on Mechanical 15 and a copy on Mechanical 2, the 1.7 x 0.95 mm assembly outline on Mechanical 13. Nominal
    rather than least density: the board is reflowed, not space-limited, and the larger toe fillet is easier to
    inspect and rework. The 3D body is a third-party chip model (STEP in models/, used unchanged, placed at the
    footprint origin with no rotation or offset); H is the overall height the footprint states."""
    fp = Footprint(name, desc)
    fp.smd("1", -0.8, 0, 0.9, 1.0); fp.smd("2", 0.8, 0, 0.9, 1.0)
    fp.line(-0.05, 0.4, 0.05, 0.4, 0.2); fp.line(-0.05, -0.4, 0.05, -0.4, 0.2)
    fp.rect("Mechanical 15", -1.5, -0.75, 1.5, 0.75, CY_W)
    fp.track("Mechanical 15", -0.475, 0, 0.475, 0, 0.05); fp.track("Mechanical 15", 0, -0.475, 0, 0.475, 0.05)
    fp.rect("Mechanical 13", -0.85, -0.475, 0.85, 0.475, 0.1)
    fp.rect("Mechanical 2", -1.5, -0.75, 1.5, 0.75, CY_W)
    fp.height, fp.model_file, fp.own_courtyard = H, OUT / "models" / model, True
    return fp


LEAD_T = 0.15   # lead frame thickness, mm


def gull(name, desc, pins, pitch, L, T, W, body, H, rows, standoff=0.05):
    """Two-row gull-wing package. rows = (left column pin numbers top->bottom, right column top->bottom)."""
    length, width, c = ipc_two_terminal_or_gull(L, T, W, GULL_N)
    fp = Footprint(name, desc)
    lead_t, lead_w = (T[0] + T[1]) / 2, (W[0] + W[1]) / 2
    shoulder = standoff + (H - standoff) * 0.45
    span = (L[0] + L[1]) / 2
    for side, column in ((-1, rows[0]), (1, rows[1])):
        n = len(column)
        for i, pin in enumerate(column):
            if pin is None:
                continue
            y = (n - 1) / 2 * pitch - i * pitch
            fp.smd(pin, side * c, y, length, width)
            toe, heel, edge = side * span / 2, side * (span / 2 - lead_t), side * body[0] / 2
            lo, hi = sorted((toe, heel))
            fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, 0, LEAD_T, TIN, outline=False)              # foot
            lo, hi = sorted((heel, heel - side * LEAD_T))
            fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, LEAD_T, shoulder, TIN, outline=False)        # riser
            lo, hi = sorted((heel, edge))
            fp.body(lo, y - lead_w / 2, hi, y + lead_w / 2, shoulder - LEAD_T, shoulder, TIN, outline=False)  # shoulder
    bw, bl = body
    fp.body(-bw / 2, -bl / 2, bw / 2, bl / 2, standoff, H, BLACK)
    d = min(bw, bl) * 0.12
    x1d, y1d = -bw / 2 + 2 * d, bl / 2 - 2 * d
    fp.body(x1d - d / 2, y1d - d / 2, x1d + d / 2, y1d + d / 2, H, H + 0.02, GREY, outline=False)          # pin-1 mark
    # silk: top and bottom body edges inside the land columns, pin-1 dot beside pad 1
    inner = c - length / 2 - SILK_GAP - SILK_W / 2
    top = bl / 2 + SILK_W / 2
    edge = min(bw / 2, inner)
    fp.line(-edge, top, edge, top); fp.line(-edge, -top, edge, -top)
    y1 = (len(rows[0]) - 1) / 2 * pitch
    fp.dot(-c - length / 2 - SILK_GAP - 0.3, y1, 0.2)
    return fp, H


def build():
    fps = []
    fps.append(passive_0603("RESC1608X55N", "Chip resistor 0603 (1608 metric), IPC-7351B nominal density, hand-drawn land",
                            0.55, "chip-resistor-0603.step"))
    fps.append(passive_0603("CAPC1608X90N", "Ceramic capacitor 0603 (1608 metric), IPC-7351B nominal density, hand-drawn land",
                            0.90, "chip-capacitor-0603.step"))
    fps.append(chip("LEDC1608X80N", "Chip LED 0603 (1608 metric), IPC-7351B density N; pad K = cathode",
                    (1.5, 1.7), (0.7, 0.9), (0.20, 0.50), 0.80, WHITE_DIFF, TIN, pads=("K", "A"), polarity=True, top_rgb=GREEN))
    fps[-1].model_file = OUT / "models" / "ipc-chip-led-0603.step"
    fp, _ = gull("SOT95P280X145-5N", "SOT-23-5 (SOT-25), 0.95 mm pitch, IPC-7351B density N", 5, 0.95,
                 (2.6, 3.0), (0.30, 0.60), (0.30, 0.50), (1.6, 2.9), 1.45, (["1", "2", "3"], ["5", None, "4"]))
    fp.model_file = OUT / "models" / "ipc-sot23-5.step"
    fps.append(fp)
    fp, _ = gull("SOIC127P600X175-8N", "SOIC-8 / SO-8, 1.27 mm pitch, 3.9 mm body, IPC-7351B density N", 8, 1.27,
                 (5.8, 6.2), (0.40, 1.27), (0.31, 0.51), (3.9, 4.9), 1.75, (["1", "2", "3", "4"], ["8", "7", "6", "5"]))
    fp.model_file = OUT / "models" / "ipc-soic-8.step"
    fps.append(fp)
    for n in (2, 6):
        fp = Footprint(f"HDR254P1X{n:02d}V", f"Pin header 1x{n}, 2.54 mm pitch, vertical, through-hole")
        y0 = (n - 1) / 2 * 2.54
        for i in range(n):
            fp.tht(str(i + 1), 0, y0 - i * 2.54, (1.7, 1.7), 1.0, "rectangular" if i == 0 else "round")
            fp.body(-0.32, y0 - i * 2.54 - 0.32, 0.32, y0 - i * 2.54 + 0.32, -3.0, 8.5, GOLD, outline=False)
        fp.body(-1.27, -n * 1.27, 1.27, n * 1.27, 0, 2.5, BLACK)
        e = 1.27 + SILK_W / 2 + 0.05
        fp.line(-e, n * 1.27 + 0.05, e, n * 1.27 + 0.05); fp.line(-e, -n * 1.27 - 0.05, e, -n * 1.27 - 0.05)
        fp.line(-e, n * 1.27 + 0.05, -e, -n * 1.27 - 0.05); fp.line(e, n * 1.27 + 0.05, e, -n * 1.27 - 0.05)
        fp.dot(-e - 0.35, y0, 0.25)
        fps.append(fp)
    fp = Footprint("TP150R", "Test point, 1.5 mm round SMD pad")
    fp.smd("1", 0, 0, 1.5, 1.5, shape="round")
    fp.body(-0.53, -0.53, 0.53, 0.53, 0, 0.03, TIN, outline=False)   # solder-coated pad (a test pad has no component)
    fp.body(-0.2, -0.2, 0.2, 0.2, 0.03, 0.05, GREY, outline=False)    # probe dimple
    fps.append(fp)
    fps.append(usb_c())
    return fps


def usb_c():
    """16-pin USB-C receptacle, top mount, used power-only (HRO TYPE-C-31-M-12).
    Land pattern from the maker's recommended PCB layout (component side, tolerance +/-0.05 mm): 12 lands 1.14 mm
    long (4 x 0.60 mm, 8 x 0.30 mm, 0.5 mm pitch; outer pairs at +/-3.20 and +/-2.40 mm), two 0.60 mm locating
    holes 5.78 mm apart, four plated shell slots 8.65 mm apart (front 0.90 x 2.00 mm pad / 0.60 x 1.70 mm slot,
    rear 0.90 x 1.70 mm pad / 0.60 x 1.40 mm slot). The drawing has no keep-out; its PCB edge line is 5.79 mm in
    front of the locating holes (y = 6.86 here), so the shell front overhangs the board edge by 0.49 mm.
    Origin: centre of the SMD pad row; +Y points out of the receptacle mouth (put y = 6.86 on the board edge).
    VBUS = 1 (A4/B9, B4/A9), CC1 = 2 (A5), CC2 = 3 (B5), GND = 4 (A1/B12, B1/A12), shield = 5; D+/D-/SBU pads stay unconnected."""
    fp = Footprint("USB_C_RECEPT_TOP_16P", "USB Type-C receptacle, 16-pin USB 2.0, top mount (HRO TYPE-C-31-M-12 land pattern), used power-only")
    HOLE_Y, EDGE_Y, L = 1.07, 6.86, 1.14            # locating holes and the drawing's PCB edge line; land length
    for x, des in ((-3.20, "4"), (3.20, "4"), (-2.40, "1"), (2.40, "1")):
        fp.smd(des, x, 0, 0.6, L)
    for x, des in ((-1.75, "B8"), (-1.25, "2"), (-0.75, "B7"), (-0.25, "A6"), (0.25, "A7"), (0.75, "B6"), (1.25, "A8"), (1.75, "3")):
        fp.smd(des, x, 0, 0.3, L)
    for x in (-4.325, 4.325):
        fp.tht("5", x, HOLE_Y - 0.50, (0.9, 2.0), 0.6, "round", slot=1.7)
        fp.tht("5", x, HOLE_Y + 3.68, (0.9, 1.7), 0.6, "round", slot=1.4)
    for x in (-2.89, 2.89):
        fp.npth(x, HOLE_Y, 0.6)
    # Body from the maker's outline: shell 8.94 x 3.26 mm, an obround tube 7.35 mm long (wall 0.2 mm) whose front is
    # 6.28 mm ahead of the locating pegs; tongue 6.6 x 0.7 mm with 12 contacts per side at 0.5 mm pitch; two plastic
    # locating pegs (0.50 mm); four shell tabs through the plated slots; lead tails 0.40 mm behind the shell.
    W, H, T, Y0, Y1 = 4.47, 3.26, 0.2, HOLE_Y - 1.07, HOLE_Y + 6.28
    R, cx, zc = H / 2, W - H / 2, H / 2
    def obround(r, n=8):
        right = [(cx + r * math.cos(math.pi * (k / n - 0.5)), zc + r * math.sin(math.pi * (k / n - 0.5))) for k in range(n + 1)]
        return right + [(-x, 2 * zc - z) for x, z in right]
    fp.step.ring_y(obround(R), obround(R - T), Y0, Y1, GREY)                    # shell
    fp.extent.append((-W, Y0, W, Y1)); fp.height = max(fp.height, H)
    fp.body(-cx, Y0, cx, Y0 + 0.8, T, H - T, BLACK, outline=False)             # rear insulator (inside the shell)
    fp.body(-3.9, Y0, 3.9, Y0 + 0.8, 0.7, 2.56, BLACK, outline=False)
    fp.body(-3.3, Y0 + 0.8, 3.3, Y1 - 0.8, 1.33, 2.03, BLACK, outline=False)  # tongue
    for k in range(12):
        x = -2.75 + 0.5 * k
        fp.body(x - 0.125, Y0 + 1.1, x + 0.125, Y1 - 1.1, 2.03, 2.07, GOLD, outline=False)  # top-row contacts
        fp.body(x - 0.125, Y0 + 1.1, x + 0.125, Y1 - 1.1, 1.29, 1.33, GOLD, outline=False)  # bottom-row contacts
    for x, w in ((-3.20, 0.6), (3.20, 0.6), (-2.40, 0.6), (2.40, 0.6), (-1.75, 0.3), (-1.25, 0.3), (-0.75, 0.3),
                 (-0.25, 0.3), (0.25, 0.3), (0.75, 0.3), (1.25, 0.3), (1.75, 0.3)):
        fp.body(x - w / 2 * 0.8, Y0 - 0.40, x + w / 2 * 0.8, Y0 + 0.2, 0, 0.15, GOLD, outline=False)   # SMD lead tails
    for x in (-2.89, 2.89):
        fp.step.post_z(x, HOLE_Y, 0.5, -0.8, T, BLACK)                         # locating pegs
    for x in (-4.325, 4.325):
        fp.body(x - 0.15, HOLE_Y - 0.50 - 0.7, x + 0.15, HOLE_Y - 0.50 + 0.7, -1.05, zc, GREY, outline=False)  # shell tabs
        fp.body(x - 0.15, HOLE_Y + 3.68 - 0.55, x + 0.15, HOLE_Y + 3.68 + 0.55, -1.05, zc, GREY, outline=False)
    for x in (-4.47, 4.47):   # shell sides, 0.26 mm clear of the slot lands, stopping short of the board edge
        fp.line(x, HOLE_Y - 0.50 + 1.0 + 0.26, x, HOLE_Y + 3.68 - 0.85 - 0.26); fp.line(x, HOLE_Y + 3.68 + 0.85 + 0.26, x, EDGE_Y - 0.26)
    return fp


#: Symbol -> (footprint, pin->pad map) for the demo SchLib.
LINKS = {
    "RES": ("RESC1608X55N", "(1:1),(2:2)"),
    "CAP": ("CAPC1608X90N", "(1:1),(2:2)"),
    "LED": ("LEDC1608X80N", "(1:A),(2:K)"),
    "TP": ("TP150R", "(1:1)"),
    "LDO_3V3_SOT23-5": ("SOT95P280X145-5N", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
    "TEMP_SENSOR_I2C": ("SOIC127P600X175-8N", "(1:1),(2:2),(3:3),(4:4),(5:5),(6:6),(7:7),(8:8)"),
    "HDR_1X2": ("HDR254P1X02V", "(1:1),(2:2)"),
    "HDR_1X6": ("HDR254P1X06V", "(1:1),(2:2),(3:3),(4:4),(5:5),(6:6)"),
    "USB_C_POWER": ("USB_C_RECEPT_TOP_16P", "(1:1),(2:2),(3:3),(4:4),(5:5)"),
}


def main() -> int:
    resources, assets = [], []
    asset_dir = OUT / "EtchDemoFootprints.desired.assets"
    asset_dir.mkdir(exist_ok=True)
    for fp in build():
        resource, text = fp.finish(courtyard=not fp.own_courtyard)
        sha = resource["spec"]["primitives"][-1]["model_sha256"]
        (asset_dir / f"{sha}.step").write_text(text, encoding="utf-8", newline="\n")
        assets.append({"kind": "step", "path": f"{sha}.step", "sha256": sha})
        resources.append(resource)
    for stale in asset_dir.glob("*.step"):
        if stale.name not in {a["path"] for a in assets}:
            stale.unlink()
    bundle = {"schema": "org.etch.library-bundle", "version": "1.0.0", "library_kind": "PcbLib",
              "library_name": "EtchDemoFootprints",
              "layer_profile": {"schema": "org.etch.library-layer-profile", "version": "1.0.0", "id": "native-layer-identities",
                                "roles": {}, "ambiguities": []}, "assets": sorted(assets, key=lambda a: a["path"]), "resources": resources}
    with open(OUT / "EtchDemoFootprints.desired.json", "w", encoding="utf-8") as handle:
        json.dump(bundle, handle, indent=1, sort_keys=True)
    print(len(resources), "footprints")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
