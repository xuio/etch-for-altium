#!/usr/bin/env python3
"""Sheet book of the six-layer BGA test board (examples/test-boards/bga6): three A3 sheets.

  MEMORY (top)  FPGA bank 34 + HyperRAM + bank 14 with the 50 MHz oscillator; sheet symbols for the other two
  CONFIG        FPGA configuration bank: JTAG header, mode straps, PROGRAM_B / INIT_B / DONE pull-ups
  POWER         FPGA supply and ground units, supply header, decoupling, power LED

Coordinates in mil on the 100 mil grid; wire ends at pins come from the library (EtchBga6.desired.json), turned with
the placed symbol. The FPGA connects through short pin stubs with net labels (the usual style for a BGA's banks);
the rails use power ports. Usage: generate_bga6_book.py <out.json> <schlib content hash>
"""
import json
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
EX = ROOT / "examples" / "test-boards" / "bga6"
M = 10000
_DIR = {"0 Degrees": (1, 0), "90 Degrees": (0, 1), "180 Degrees": (-1, 0), "270 Degrees": (0, -1)}
PINS = {}
for _r in json.loads((EX / "EtchBga6.desired.json").read_text())["resources"]:
    for _p in _r["spec"]["primitives"]:
        if _p["kind"] == "pin":
            _x, _y = (int(round(float(v.replace("mil", "")))) for v in _p["at"])
            _l = int(round(float(_p["length"].replace("mil", ""))))
            _dx, _dy = _DIR[_p["orientation"]]
            PINS[(_r["name"], _p["designator"])] = (_x + _l * _dx, _y + _l * _dy, _p.get("part", 1), _p["name"])

objs = {"MEMORY": [], "CONFIG": [], "POWER": []}
nets: dict[str, list[str]] = {}
placed = {}
cur = "MEMORY"
_ids = {}


def page(k):
    global cur
    cur = k


def nid(prefix):
    _ids[prefix] = _ids.get(prefix, 0) + 1
    return f"{prefix}{_ids[prefix]}"


OFFSET = {"MEMORY": (0, 11600), "CONFIG": (16500, 11600), "POWER": (0, 0)}  # A3-sized regions of one A1 sheet


def p(x, y):
    dx, dy = OFFSET[cur]
    return {"x": (x + dx) * M, "y": (y + dy) * M}


def turn(x, y, rot): return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot % 360]


def sym(lib, des, x, y, rot=0, comment=None, part=1):
    placed[(cur, des, part)] = (lib, x, y, rot)
    o = {"kind": "symbol", "id": f"{des}" + (f"-{part}" if part > 1 or lib.startswith("XC7S") else ""), "lib_ref": lib,
         "designator": des, "at": p(x, y), "rotation": rot}
    if part > 1 or lib.startswith("XC7S"):
        o["part"] = part
    if comment:
        o["comment"] = comment
    objs[cur].append(o)


def pin(des, number, part=1):
    lib, x0, y0, rot = placed[(cur, des, part)]
    px, py, ppart, _ = PINS[(lib, number)]
    assert ppart == part, (des, number, ppart, part)
    x, y = turn(px, py, rot)
    return (x0 + x, y0 + y)


def member(des, number):
    """Compiled pin identity: a multi-part symbol's pins carry the part letter (U1A, U1B, ...)."""
    lib = next(v[0] for k, v in placed.items() if k[1] == des)
    part = PINS[(lib, number)][2]
    return f"{des}{chr(64 + part)}" if lib == "XC7S15_FTGB196" else des


def join(name, des, number):
    nets.setdefault(name, []).append(f"sheet:MAIN::{member(des, number)}.{number}")


def wire(*pts):
    pts = [q for i, q in enumerate(pts) if i == 0 or q != pts[i - 1]]
    if len(pts) > 1:
        objs[cur].append({"kind": "wire", "id": nid("W"), "vertices": [p(*q) for q in pts]})
def junction(x, y): objs[cur].append({"kind": "junction", "at": p(x, y)})
def label(name, x, y): objs[cur].append({"kind": "net_label", "id": nid("L"), "net": name, "at": p(x, y)})
def noerc(at): objs[cur].append({"kind": "no_erc", "at": p(*at)})
def text(v, x, y, size=100): objs[cur].append({"kind": "text", "id": nid("T"), "value": v, "at": p(x, y), "font_size_mil": size})


def port(name, x, y, gnd=False):
    objs[cur].append({"kind": "power_port", "id": nid("P"), "net": name, "style": "power_gnd" if gnd else "bar",
                      "at": p(x, y), "rotation": 270 if gnd else 90})


def stub_label(des, number, name, part=1, length=500):
    """Pin stub with a net label on it (left-edge pins run left, right-edge pins run right)."""
    x, y = pin(des, number, part)
    lib, x0, *_ = placed[(cur, des, part)]
    sign = -1 if x <= x0 else 1
    end = x + sign * length
    wire((x, y), (end, y))
    label(name, min(x, end) + 100, y)
    join(name, des, number)


def rail(des, number, name, part=1, dx=0):
    """Pin to a supply port above (dx: horizontal jog first)."""
    x, y = pin(des, number, part)
    if dx:
        wire((x, y), (x + dx, y), (x + dx, y + 200)); port(name, x + dx, y + 200)
    else:
        wire((x, y), (x, y + 200)); port(name, x, y + 200)
    join(name, des, number)


def ground(des, number, part=1, dx=0):
    x, y = pin(des, number, part)
    if dx:
        wire((x, y), (x + dx, y), (x + dx, y - 200)); port("GND", x + dx, y - 200, True)
    else:
        wire((x, y), (x, y - 200)); port("GND", x, y - 200, True)
    join("GND", des, number)


def pull(ref, value, at, net, rail_name=None, dx=0):
    """Vertical resistor whose lower pin sits on (at + dx): to a rail above (pull-up) or ground below (pull-down)."""
    x, y = at[0] + dx, at[1]
    if rail_name:
        sym("RES", ref, x, y + 200, 90, value)      # pin 1 bottom (x, y), pin 2 top
        wire(pin(ref, "1"), (x, y)); rail(ref, "2", rail_name); join(net, ref, "1")
    else:
        sym("RES", ref, x, y - 200, 90, value)      # pin 2 top (x, y)
        wire(pin(ref, "2"), (x, y)); ground(ref, "1"); join(net, ref, "2")
    junction(x, y) if dx else None


def decoupler_row(refs, values, rail_name, x0, y0, step=600):
    """Capacitors standing in a row: tops on one rail wire with a supply port, bottoms on one ground wire."""
    for i, ref in enumerate(refs):
        sym("CAP", ref, x0 + i * step, y0, 90, values[i])
        join(rail_name, ref, "2"); join("GND", ref, "1")
    top = [pin(r, "2") for r in refs]; bot = [pin(r, "1") for r in refs]
    ty, by = top[0][1] + 200, bot[0][1] - 200
    for i, (t, b) in enumerate(zip(top, bot)):
        wire(t, (t[0], ty)); wire(b, (b[0], by))
    xs = [t[0] for t in top]
    wire(*[(x, ty) for x in [xs[0] - 300] + xs]); port(rail_name, xs[0] - 300, ty)
    wire(*[(x, by) for x in [xs[0] - 300] + xs]); port("GND", xs[0] - 300, by, True)
    for x in xs[:-1]:
        junction(x, ty); junction(x, by)


# ======================================================== MEMORY
page("MEMORY")
FPGA = "XC7S15_FTGB196"
HR = {"HR_CS_N": "A3", "HR_RESET_N": "A4", "HR_CK": "B2", "HR_RWDS": "C3", "HR_DQ0": "D3", "HR_DQ1": "D2", "HR_DQ2": "C4",
      "HR_DQ3": "D4", "HR_DQ4": "D5", "HR_DQ5": "E3", "HR_DQ6": "E2", "HR_DQ7": "E1"}
# FPGA balls of the HyperBus (bank 34, outer two columns and the bottom row: top-layer escape towards the memory)
FP = {"HR_CS_N": "B1", "HR_RESET_N": "C1", "HR_CK": "D1", "HR_DQ0": "F1", "HR_RWDS": "G1", "HR_DQ1": "H1", "HR_DQ2": "J1",
      "HR_DQ3": "L1", "HR_DQ4": "M1", "HR_DQ5": "N1", "HR_DQ6": "P2", "HR_DQ7": "P3"}
CLK_BALL = "D14"
text("HYPERBUS MEMORY", 1500, 10900, 140)
sym("HYPERRAM_X8_BGA24", "U2", 3200, 8600, comment="IS66WVH8M8DBLL-100B1LI")
for name, ball in HR.items():
    stub_label("U2", ball, name)
for b in ("A2", "A5", "B1", "B5", "C2", "C5"):
    noerc(pin("U2", b))
rail("U2", "B4", "+3V3", dx=-400)
for b in ("D1", "E4"):
    rail("U2", b, "+3V3", dx=-700 if b == "D1" else -1000)
for b, dx in (("B3", -400), ("C1", -700), ("E5", -1000)):
    ground("U2", b, dx=dx)
x0 = pin("U2", "A3")[0] - 800
pull("R8", "10k", (x0, pin("U2", "A3")[1]), "HR_CS_N", "+3V3")
pull("R7", "10k", (x0 - 600, pin("U2", "A4")[1]), "HR_RESET_N", "+3V3")
wire((x0, pin("U2", "A3")[1]), (pin("U2", "A3")[0] - 500, pin("U2", "A3")[1]))
wire((x0 - 600, pin("U2", "A4")[1]), (pin("U2", "A4")[0] - 500, pin("U2", "A4")[1]))
text("HyperRAM decoupling", 1500, 4400)
decoupler_row(["C15", "C16"], ["100nF", "100nF"], "+3V3", 2000, 3600)
sym(FPGA, "U1", 9200, 10400, comment="XC7S15-1FTGB196C", part=1)
for name, ball in FP.items():
    stub_label("U1", ball, name, part=1)
sym(FPGA, "U1", 14200, 10400, comment="XC7S15-1FTGB196C", part=2)
stub_label("U1", CLK_BALL, "CLK_50M", part=2)
text("50 MHz CLOCK", 1500, 2600, 140)
sym("OSC_3225", "Y1", 3200, 2000, comment="50 MHz 3.3 V")
rail("Y1", "4", "+3V3", dx=-400)
x, y = pin("Y1", "1"); wire((x, y), (x - 400, y), (x - 400, pin("Y1", "4")[1])); junction(x - 400, pin("Y1", "4")[1])
join("+3V3", "Y1", "1")
ground("Y1", "2", dx=-400)
stub_label("Y1", "3", "CLK_50M")
decoupler_row(["C17"], ["100nF"], "+3V3", 6000, 1600)

# ======================================================== CONFIG
page("CONFIG")
text("FPGA CONFIGURATION AND JTAG", 1500, 10900, 140)
sym("HDR_1X6_JTAG", "X2", 1500, 8600, comment="Header 1x6")
rail("X2", "1", "+3V3", dx=300)
for n, net in (("2", "JTAG_TMS"), ("3", "JTAG_TCK"), ("4", "JTAG_TDO"), ("5", "JTAG_TDI")):
    stub_label("X2", n, net, length=700)
ground("X2", "6", dx=300)
sym(FPGA, "U1", 8800, 9000, comment="XC7S15-1FTGB196C", part=3)
for ball, net in (("A7", "JTAG_TCK"), ("M6", "JTAG_TMS"), ("P7", "JTAG_TDI"), ("P6", "JTAG_TDO")):
    stub_label("U1", ball, net, part=3)
# mode straps M[2:0] = 101 (JTAG only); CFGBVS high for a 3.3 V configuration bank
for ref, ball, up, dx in (("R4", "M7", True, -800), ("R5", "M8", False, -1300), ("R6", "M9", True, -1800)):
    at = pin("U1", ball, 3)
    wire(at, (at[0] + dx, at[1])); label({"M7": "FPGA_M0", "M8": "FPGA_M1", "M9": "FPGA_M2"}[ball], at[0] + dx + 100, at[1])
    pull(ref, "1k", (at[0] + dx, at[1]), {"M7": "FPGA_M0", "M8": "FPGA_M1", "M9": "FPGA_M2"}[ball], "+3V3" if up else None)
    join({"M7": "FPGA_M0", "M8": "FPGA_M1", "M9": "FPGA_M2"}[ball], "U1", ball)
at = pin("U1", "N7", 3); wire(at, (at[0] - 400, at[1])); x = at[0] - 400
wire((x, at[1]), (x, at[1] - 300)); port("+3V3", x, at[1] - 300)
join("+3V3", "U1", "N7")
for ref, ball, val, net, dx in (("R1", "L7", "4.7k", "FPGA_PROGRAM_B", 600), ("R2", "P8", "4.7k", "FPGA_INIT_B", 1100),
                                ("R3", "P9", "330", "FPGA_DONE", 1600)):
    at = pin("U1", ball, 3)
    wire(at, (at[0] + dx, at[1])); label(net, at[0] + 100, at[1])
    pull(ref, val, (at[0] + dx, at[1]), net, "+3V3")
    join(net, "U1", ball)
for ball in ("A8", "J8", "J7", "F7", "F8", "B8", "G7", "G8", "H7", "H8"):
    noerc(pin("U1", ball, 3))
# JTAG inputs are driven by the off-board programmer, the straps only by their resistors: no driver on this sheet.
for ball in ("A7", "M6", "P7", "M7", "M8", "M9", "L7"):
    noerc(pin("U1", ball, 3))
text("M[2:0] = 101: JTAG configuration only", 6200, 4400)

# ======================================================== POWER
page("POWER")
text("FPGA SUPPLIES", 1500, 10900, 140)
sym("HDR_1X6_PWR", "X1", 1500, 9600, comment="Header 1x6")
for n, name, dx in (("1", "+3V3", 300), ("2", "+1V8", 600), ("3", "+1V0", 900)):
    rail("X1", n, name, dx=dx)
g4, g5, g6 = (pin("X1", n) for n in ("4", "5", "6"))
for q in (g4, g5, g6):
    wire(q, (q[0] + 300, q[1]))
wire((g4[0] + 300, g4[1]), (g4[0] + 300, g6[1] - 200)); port("GND", g4[0] + 300, g6[1] - 200, True)
junction(g5[0] + 300, g5[1]); junction(g6[0] + 300, g6[1])
for n in ("4", "5", "6"):
    join("GND", "X1", n)
sym(FPGA, "U1", 9800, 10400, comment="XC7S15-1FTGB196C", part=4)
sym(FPGA, "U1", 13600, 10400, comment="XC7S15-1FTGB196C", part=5)
groups: dict[tuple[int, str], list[str]] = {}
for (lib, ball), (_, _, part, name) in PINS.items():
    if lib == FPGA and part in (4, 5):
        groups.setdefault((part, name), []).append(ball)
RAILS = {"VCCINT": "+1V0", "VCCBRAM": "+1V0", "VCCAUX": "+1V8", "VCCO_0": "+3V3", "VCCO_14": "+3V3", "VCCO_34": "+3V3", "GND": "GND"}
for (part, name), balls in sorted(groups.items()):
    ends = sorted((pin("U1", b, part) for b in balls), key=lambda q: -q[1])
    x = ends[0][0] - 300
    for (px, py), b in zip(ends, sorted(balls, key=lambda b: -pin("U1", b, part)[1])):
        wire((px, py), (x, py)); join(RAILS[name], "U1", b)
    if len(ends) > 1:
        wire(*[(x, q[1]) for q in ends])
        for q in ends[1:-1]:
            junction(x, q[1])
        junction(x, ends[0][1]) if name != "GND" else junction(x, ends[-1][1])
    if name == "GND":
        wire((x, ends[-1][1]), (x, ends[-1][1] - 200)); port("GND", x, ends[-1][1] - 200, True)
    else:
        wire((x, ends[0][1]), (x - 300, ends[0][1]), (x - 300, ends[0][1] + 200)); port(RAILS[name], x - 300, ends[0][1] + 200)
text("+1V0 core (VCCINT, VCCBRAM)", 1500, 7200)
decoupler_row(["C1", "C2", "C3", "C4", "C5"], ["100nF"] * 4 + ["10uF"], "+1V0", 1900, 6400)
text("+1V8 auxiliary (VCCAUX)", 1500, 5200)
decoupler_row(["C6", "C7"], ["100nF", "100nF"], "+1V8", 1900, 4400)
text("+3V3 I/O banks (VCCO)", 1500, 3200)
decoupler_row(["C8", "C9", "C10", "C11", "C12", "C13", "C14"], ["100nF"] * 6 + ["10uF"], "+3V3", 1900, 2400)
text("POWER LED", 6600, 3200)
sym("RES", "R9", 7000, 2400, 90, "1k")
sym("LED", "LED1", 7000, 1600, 270, "Green")
rail("R9", "2", "+3V3")
wire(pin("R9", "1"), pin("LED1", "1")); label("LED_A", *pin("R9", "1")); join("LED_A", "R9", "1"); join("LED_A", "LED1", "1")
ground("LED1", "2")


def split_at_junctions(items):
    js = [(o["at"]["x"], o["at"]["y"]) for o in items if o["kind"] == "junction"]
    for o in items:
        if o["kind"] != "wire":
            continue
        out = [o["vertices"][0]]
        for b in o["vertices"][1:]:
            a = out[-1]
            inner = [j for j in js if (a["x"] == b["x"] == j[0] and min(a["y"], b["y"]) < j[1] < max(a["y"], b["y"]))
                     or (a["y"] == b["y"] == j[1] and min(a["x"], b["x"]) < j[0] < max(a["x"], b["x"]))]
            inner.sort(key=lambda j: abs(j[0] - a["x"]) + abs(j[1] - a["y"]))
            out += [{"x": x, "y": y} for x, y in inner] + [b]
        o["vertices"] = out


for k in objs:
    split_at_junctions(objs[k])


# Altium keeps every unconnected pin as a one-pin net (Net<designator>_<pin>): list them in the expected netlist.
_used = {m for ms in nets.values() for m in ms}
for (_k, _des, _part), (_lib, *_rest) in list(placed.items()):
    for (_l, _num), (_x, _y, _pp, _n) in PINS.items():
        if _l == _lib and _pp == _part and f"sheet:MAIN::{member(_des, _num)}.{_num}" not in _used:
            nets.setdefault(f"Net{_des}_{_num}", []).append(f"sheet:MAIN::{member(_des, _num)}.{_num}")


def title(t, n):
    return {"Title": t, "DocumentNumber": "ETCH-BGA6-001", "Revision": "A", "SheetNumber": str(n), "SheetTotal": "1",
            "DrawnBy": "etch"}


def sheet(t, n): return {"format": "A1", "orientation": "landscape", "title_block": title(t, n)}


book = {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
        "project": {"project_ref": "ETCH-BGA6", "page_key": "MAIN", "doc_name": "Bga6.SchDoc"},
        "sheet": sheet("FPGA, HyperBus memory, configuration and supplies", 1),
        "objects": objs["MEMORY"] + objs["CONFIG"] + objs["POWER"], "provisional": [], "children": [],
        "apply_order": ["MAIN"], "harness_definitions": [],
        "expected_netlist": [{"net": k, "members": sorted(set(v)), "scope": "project"} for k, v in sorted(nets.items())],
        "bindings": {"schlib_content_hash": sys.argv[2] if len(sys.argv) > 2 else "sha256:unbound", "prior_sheet_state": "new",
                     "prior_project_state": "new", "prior_children": {}}}
if __name__ == "__main__":
    # The book is a build intermediate (scripts/build_bga6_board.py passes a temporary path and the library hash);
    # without an output path the script only builds and checks it, and writes nothing under examples/.
    if len(sys.argv) > 1:
        json.dump(book, open(sys.argv[1], "w"), indent=1)
    print({k: len(v) for k, v in objs.items()}, len(nets), "nets")


def connectivity_check() -> list[str]:
    """Offline net check of the drawn book (wire ends and pin ends on any wire point, ports and labels by name)."""
    problems = []
    parent = {}

    def find(a):
        parent.setdefault(a, a)
        while parent[a] != a:
            parent[a] = parent[parent[a]]
            a = parent[a]
        return a

    def union(a, b): parent[find(a)] = find(b)
    for key, items in objs.items():
        segs = []
        for o in items:
            if o["kind"] == "wire":
                v = [(q["x"] // M, q["y"] // M) for q in o["vertices"]]
                for a, b in zip(v, v[1:]):
                    segs.append((a, b, o["id"]))
                    union((key, "w", o["id"]), (key, "w", o["id"]))

        def on(pt):
            return [w for a, b, w in segs if min(a[0], b[0]) <= pt[0] <= max(a[0], b[0]) and min(a[1], b[1]) <= pt[1] <= max(a[1], b[1])]
        for o in items:
            if o["kind"] == "wire":
                for q in (o["vertices"][0], o["vertices"][-1]):
                    for w in on((q["x"] // M, q["y"] // M)):
                        union((key, "w", o["id"]), (key, "w", w))
            elif o["kind"] in ("power_port", "net_label"):
                for w in on((o["at"]["x"] // M, o["at"]["y"] // M)):
                    union((key, "w", w), ("net", o["net"]))
        for (k, des, part), (lib, x0, y0, rot) in placed.items():
            if k != key:
                continue
            for (l2, number), (px, py, pp, _) in PINS.items():
                if l2 != lib or pp != part:
                    continue
                x, y = turn(px, py, rot)
                ox, oy = OFFSET[k]
                for w in on((x0 + x + ox, y0 + y + oy)):
                    union((key, "w", w), ("pin", des, number))
    groups = {}
    for a in list(parent):
        if a[0] in ("pin", "net"):
            groups.setdefault(find(a), []).append(a)
    for g in groups.values():
        names = sorted({a[1] for a in g if a[0] == "net"})
        if len(names) > 1:
            problems.append(f"short: {names}")
    want = {m.split("::")[1].replace("U1A.", "U1.").replace("U1B.", "U1.").replace("U1C.", "U1.").replace("U1D.", "U1.")
            .replace("U1E.", "U1."): n for n, ms in nets.items() for m in ms if not n.startswith("Net")}
    seen = {f"{a[1]}.{a[2]}" for a in parent if a[0] == "pin"}
    problems += [f"{m} expected {n}: pin end on no wire" for m, n in want.items() if m not in seen]
    for g in groups.values():
        names = sorted({a[1] for a in g if a[0] == "net"})
        for a in g:
            if a[0] == "pin":
                exp = want.get(f"{a[1]}.{a[2]}")
                if names and exp and exp not in names:
                    problems.append(f"{a[1]}.{a[2]} expected {exp} got {names}")
                if not names and exp:
                    problems.append(f"{a[1]}.{a[2]} expected {exp}: no port or label on its wires")
    return problems


if __name__ == "__main__":
    for line in connectivity_check()[:40]:
        print("CHECK", line)
