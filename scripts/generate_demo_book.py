#!/usr/bin/env python3
"""Sheet book for the public demo: USB-C 5 V -> 3.3 V LDO (top) + I2C temperature sensor (child).

Coordinates in mil on a 100 mil grid; the plan stores tcoord (1 mil = 10000). Every wire end that meets a pin
is computed from the demo library (EtchDemo.desired.json: pin body point + length along its outward
orientation, turned with the placed symbol), so the drawing follows the symbol geometry.

Layout contract (checked on the saved sheet with `etch sheets lint`): signal flow left to right, connectors at
the sheet edges, supply ports point up, ground ports point down at short stubs below their pins, decouplers next
to the pin they serve, net labels horizontal, no text over wires or other parts, 100 mil grid, title block filled.
"""
import json, sys
from pathlib import Path
M = 10000
def p(x, y): return {"x": x * M, "y": y * M}
objs = {"TOP": [], "SENSOR": []}
nets = {}
def net(name, *members):
    nets.setdefault(name, []).extend(members)
cur = None
def page(k):
    global cur; cur = k

_LIB = json.loads((Path(__file__).resolve().parents[1] / "examples/demo-usb-ldo/EtchDemo.desired.json").read_text())
_DIR = {"0 Degrees": (1, 0), "90 Degrees": (0, 1), "180 Degrees": (-1, 0), "270 Degrees": (0, -1)}
def _mil(v): return int(round(float(str(v).replace("mil", ""))))
PINS = {}
for _r in _LIB["resources"]:
    for _p in _r["spec"]["primitives"]:
        if _p["kind"] == "pin":
            _x, _y = map(_mil, _p["at"]); _l = _mil(_p["length"]); _dx, _dy = _DIR[_p["orientation"]]
            PINS[(_r["name"], _p["designator"])] = (_x + _l * _dx, _y + _l * _dy)
placed = {}
def _turn(x, y, rot):
    return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot % 360]
def pin(ref, designator):
    """Free (electrical) end of a placed symbol's pin, in sheet mil."""
    lib, x0, y0, rot = placed[(cur, ref)]
    x, y = _turn(*PINS[(lib, designator)], rot)
    return (x0 + x, y0 + y)
def sym(id_, lib, des, x, y, rot=0, comment=None):
    placed[(cur, des)] = (lib, x, y, rot)
    o = {"kind": "symbol", "id": id_, "lib_ref": lib, "designator": des, "at": p(x, y), "rotation": rot}
    if comment: o["comment"] = comment
    objs[cur].append(o)
def wire(id_, *pts): objs[cur].append({"kind": "wire", "id": id_, "vertices": [p(*q) for q in pts]})
def junction(x, y): objs[cur].append({"kind": "junction", "at": p(x, y)})
def pwr(id_, name, x, y, gnd=False):
    objs[cur].append({"kind": "power_port", "id": id_, "net": name, "style": "power_gnd" if gnd else "bar", "at": p(x, y), "rotation": 270 if gnd else 90})
def gnd_stub(id_, at):
    """Short wire straight down from a pin end to a ground port pointing down."""
    x, y = at; wire(id_, (x, y), (x, y - 100)); pwr(id_ + "P", "GND", x, y - 100, True)
def rail_stub(id_, name, at):
    x, y = at; wire(id_, (x, y), (x, y + 100)); pwr(id_ + "P", name, x, y + 100)
def label(id_, name, x, y):
    objs[cur].append({"kind": "net_label", "id": id_, "net": name, "at": p(x, y)})
def noerc(at): objs[cur].append({"kind": "no_erc", "at": p(*at)})
def text(id_, v, x, y, size=100): objs[cur].append({"kind": "text", "id": id_, "value": v, "at": p(x, y), "font_size_mil": size})
def port(id_, name, io, x, y, side, width=600):
    objs[cur].append({"kind": "port", "id": id_, "name": name, "io_type": io, "at": p(x, y), "side": side, "width": width * M})
def m(page_key, ref): return f"sheet:{page_key}::{ref}"

# ---------------- TOP: power (upper band) and I2C host connector (lower band) ----------------
# Connector and IC symbols have their origin at the top-left body corner and pins on the left/right edges.
page("TOP")
text("T-POWER", "USB-C INPUT AND 3.3 V REGULATOR", 800, 6700)
sym("J1", "USB_C_POWER", "J1", 800, 5700, comment="USB-C receptacle")
RAIL = pin("J1", "1")[1]
sym("U1", "LDO_3V3_SOT23-5", "U1", 4200, RAIL + 100, comment="AP2112K-3.3")
vin, en, vout, ug = pin("U1", "1"), pin("U1", "3"), pin("U1", "5"), pin("U1", "2")
# VBUS: connector -> input capacitor -> LDO VIN; EN tied to VIN at the regulator
sym("C1", "CAP", "C1", vin[0] - 700, RAIL - 400, 90, "10uF 10V")
wire("W-VBUS", pin("J1", "1"), vin)
label("L-VBUS", "VBUS", pin("J1", "1")[0] + 300, RAIL)
x = pin("C1", "2")[0]; wire("W-C1", pin("C1", "2"), (x, RAIL)); junction(x, RAIL)
gnd_stub("W-C1G", pin("C1", "1"))
wire("W-EN", en, (en[0] - 200, en[1]), (en[0] - 200, RAIL)); junction(en[0] - 200, RAIL)
wire("W-U1G", ug, (ug[0] - 100, ug[1]), (ug[0] - 100, ug[1] - 200)); pwr("P-U1G", "GND", ug[0] - 100, ug[1] - 200, True)
noerc(pin("U1", "4"))
# USB-C sink: 5.1k pull-downs on CC1/CC2, ground and shield to GND
cc1, cc2, g, sh = pin("J1", "2"), pin("J1", "3"), pin("J1", "4"), pin("J1", "5")
sym("R2", "RES", "R2", cc2[0] + 600, sh[1], 90, "5.1k")
sym("R1", "RES", "R1", cc2[0] + 1100, sh[1], 90, "5.1k")
wire("W-CC1", cc1, (pin("R1", "2")[0], cc1[1]), pin("R1", "2")); label("L-CC1", "CC1", cc1[0] + 300, cc1[1])
wire("W-CC2", cc2, (pin("R2", "2")[0], cc2[1]), pin("R2", "2")); label("L-CC2", "CC2", cc2[0] + 300, cc2[1])
gnd_stub("W-R1G", pin("R1", "1")); gnd_stub("W-R2G", pin("R2", "1"))
wire("W-GND1", g, (g[0] + 200, g[1]), (g[0] + 200, sh[1] - 300)); pwr("P-J1G", "GND", g[0] + 200, sh[1] - 300, True)
wire("W-SHLD", sh, (sh[0] + 200, sh[1])); junction(sh[0] + 200, sh[1])
# 3.3 V output: output capacitor at VOUT, rail port, power LED, output header at the right edge
sym("C2", "CAP", "C2", vout[0] + 500, RAIL - 400, 90, "10uF 10V")
sym("R3", "RES", "R3", vout[0] + 1800, RAIL - 400, 90, "1k")
sym("D1", "LED", "D1", vout[0] + 1800, RAIL - 1000, 270, "Green")
sym("J2", "HDR_1X2", "J2", 8800, RAIL + 100, comment="Header 1x2")
wire("W-3V3", vout, pin("J2", "1"))
for ref, wid in (("C2", "W-C2"), ("R3", "W-R3")):
    x = pin(ref, "2")[0]; wire(wid, pin(ref, "2"), (x, RAIL)); junction(x, RAIL)
gnd_stub("W-C2G", pin("C2", "1"))
xp = vout[0] + 1000
wire("W-3V3P", (xp, RAIL), (xp, RAIL + 200)); junction(xp, RAIL); pwr("P-3V3A", "+3V3", xp, RAIL + 200)
wire("W-LED", pin("R3", "1"), pin("D1", "1")); label("L-LEDA", "LED_A", pin("R3", "1")[0], pin("R3", "1")[1] - 100)
gnd_stub("W-D1G", pin("D1", "2"))
j2g = pin("J2", "2")
wire("W-J2G", j2g, (j2g[0] - 200, j2g[1]), (j2g[0] - 200, j2g[1] - 200)); pwr("P-J2G", "GND", j2g[0] - 200, j2g[1] - 200, True)
# I2C host header at the left edge, wired to the sensor sheet
text("T-I2C", "I2C HOST CONNECTOR", 800, 3500)
sym("J3", "HDR_1X6", "J3", 800, 2900, comment="Header 1x6")
SX, TOP_EDGE = 4000, pin("J3", "2")[1] + 300  # entries 300/400/500 mil below the top edge line up with J3 pins 2-4
v3, g3 = pin("J3", "1"), pin("J3", "5")
wire("W-J3P", v3, (v3[0] + 300, v3[1]), (v3[0] + 300, v3[1] + 200)); pwr("P-3V3C", "+3V3", v3[0] + 300, v3[1] + 200)
wire("W-SDA", pin("J3", "2"), (SX, pin("J3", "2")[1]))
wire("W-SCL", pin("J3", "3"), (SX, pin("J3", "3")[1]))
wire("W-ALERT", pin("J3", "4"), (SX, pin("J3", "4")[1]))
wire("W-J3G", g3, (g3[0] + 300, g3[1]), (g3[0] + 300, g3[1] - 200)); pwr("P-J3G", "GND", g3[0] + 300, g3[1] - 200, True)
noerc(pin("J3", "6"))
objs["TOP"].append({"kind": "sheet_symbol", "id": "SENSOR", "at": p(SX, TOP_EDGE - 1000), "size": {"w": 1800 * M, "h": 1000 * M},
    "designator": "SENSOR", "file_name": "Sensor.SchDoc", "child_sheet": "sensor", "entries": [
    {"id": "E-SDA", "name": "SDA", "side": "left", "offset": 300 * M, "io_type": "bidirectional"},
    {"id": "E-SCL", "name": "SCL", "side": "left", "offset": 400 * M, "io_type": "input"},
    {"id": "E-ALERT", "name": "ALERT", "side": "left", "offset": 500 * M, "io_type": "output"}]})
T = "TOP"
net("VBUS", m(T, "J1.1"), m(T, "C1.2"), m(T, "U1.1"), m(T, "U1.3"))
net("CC1", m(T, "J1.2"), m(T, "R1.2")); net("CC2", m(T, "J1.3"), m(T, "R2.2"))
net("+3V3", m(T, "U1.5"), m(T, "C2.2"), m(T, "R3.2"), m(T, "J2.1"), m(T, "J3.1"))
net("LED_A", m(T, "R3.1"), m(T, "D1.1"))
net("NetJ3_6", m(T, "J3.6")); net("NetU1_4", m(T, "U1.4"))  # no-ERC pins: Altium keeps them as one-pin nets
net("SDA", m(T, "J3.2")); net("SCL", m(T, "J3.3")); net("ALERT", m(T, "J3.4"))
net("GND", m(T, "J1.4"), m(T, "J1.5"), m(T, "C1.1"), m(T, "R1.1"), m(T, "R2.1"), m(T, "U1.2"), m(T, "C2.1"), m(T, "D1.2"), m(T, "J2.2"), m(T, "J3.5"))

# ---------------- SENSOR ----------------
page("SENSOR")
text("S-T", "I2C TEMPERATURE SENSOR", 800, 6700)
sym("U2", "TEMP_SENSOR_I2C", "U2", 5500, 4200, comment="LM75B")
sda, scl, os_, vdd, ug = pin("U2", "1"), pin("U2", "2"), pin("U2", "3"), pin("U2", "8"), pin("U2", "4")
port("PORT-SDA", "SDA", "bidirectional", 1000, sda[1], "left")
port("PORT-SCL", "SCL", "input", 1000, scl[1], "left")
wire("S-SDA", (1600, sda[1]), sda)
wire("S-SCL", (1600, scl[1]), scl)
# I2C pull-ups above the bus, each to its own +3V3 port
sym("R4", "RES", "R4", 2600, sda[1] + 500, 90, "4.7k")
sym("R5", "RES", "R5", 3200, sda[1] + 500, 90, "4.7k")
wire("S-R4", pin("R4", "1"), (pin("R4", "1")[0], sda[1])); junction(pin("R4", "1")[0], sda[1])
wire("S-R5", pin("R5", "1"), (pin("R5", "1")[0], scl[1])); junction(pin("R5", "1")[0], scl[1])
rail_stub("S-R4P", "+3V3", pin("R4", "2")); rail_stub("S-R5P", "+3V3", pin("R5", "2"))
# supply with its decoupler right at VDD
vx = vdd[0] - 300
wire("S-VDD", vdd, (vx, vdd[1]), (vx, vdd[1] + 900)); pwr("S-3V3A", "+3V3", vx, vdd[1] + 900)
sym("C3", "CAP", "C3", vx - 500, vdd[1] + 500, 90, "100nF 16V")
wire("S-C3", pin("C3", "2"), (vx, pin("C3", "2")[1])); junction(vx, pin("C3", "2")[1])
gnd_stub("S-C3G", pin("C3", "1"))
# address pins and GND strapped to one ground port
a0, a1, a2 = pin("U2", "7"), pin("U2", "6"), pin("U2", "5")
ax = a0[0] - 200
wire("S-ADDR", a0, (ax, a0[1]), (ax, ug[1] - 200)); pwr("S-ADDRG", "GND", ax, ug[1] - 200, True)
for wid, q in (("S-A1", a1), ("S-A2", a2), ("S-GND", ug)):
    wire(wid, q, (ax, q[1])); junction(ax, q[1])
# open-drain ALERT output with its pull-up, out to the right edge
sym("R6", "RES", "R6", os_[0] + 600, os_[1] + 400, 90, "10k")
port("PORT-ALERT", "ALERT", "output", 8400, os_[1], "right")
wire("S-OS", os_, (8400, os_[1]))
wire("S-R6", pin("R6", "1"), (pin("R6", "1")[0], os_[1])); junction(pin("R6", "1")[0], os_[1])
rail_stub("S-R6P", "+3V3", pin("R6", "2"))
S = "SENSOR"
net("SDA", m(S, "U2.1"), m(S, "R4.1")); net("SCL", m(S, "U2.2"), m(S, "R5.1")); net("ALERT", m(S, "U2.3"), m(S, "R6.1"))
net("+3V3", m(S, "U2.8"), m(S, "C3.2"), m(S, "R6.2"), m(S, "R4.2"), m(S, "R5.2"))
net("GND", m(S, "U2.4"), m(S, "U2.5"), m(S, "U2.6"), m(S, "U2.7"), m(S, "C3.1"))

# every wire that passes through a junction carries an explicit vertex there (validator rule)
def split_at_junctions(items):
    js = [(o["at"]["x"], o["at"]["y"]) for o in items if o["kind"] == "junction"]
    for o in items:
        if o["kind"] != "wire": continue
        out = [o["vertices"][0]]
        for b in o["vertices"][1:]:
            a = out[-1]
            inner = [j for j in js if (a["x"] == b["x"] == j[0] and min(a["y"], b["y"]) < j[1] < max(a["y"], b["y"]))
                     or (a["y"] == b["y"] == j[1] and min(a["x"], b["x"]) < j[0] < max(a["x"], b["x"]))]
            inner.sort(key=lambda j: abs(j[0] - a["x"]) + abs(j[1] - a["y"]))
            out += [{"x": x, "y": y} for x, y in inner] + [b]
        o["vertices"] = out
for k in objs: split_at_junctions(objs[k])

def title(sheet_title, number):
    # Per-document title block: document parameters + "=Name" strings in the standard title block.
    return {"Title": sheet_title, "DocumentNumber": "ETCH-DEMO-001", "Revision": "A",
            "SheetNumber": str(number), "SheetTotal": "2", "DrawnBy": "etch"}
def symbols(k): return [o["id"] for o in objs[k] if o["kind"] == "symbol"]
prov_top = [{"id": "FOOTPRINTS-TOP", "reason": "Footprints are linked in the board step; SCL is driven by the off-board I2C host on J3",
             "owner": "etch demo", "replacement_key": "demo-footprints-top", "object_ids": symbols("TOP")}]
prov_sensor = [{"id": "FOOTPRINTS-SENSOR", "reason": "Footprints are linked in the board step", "owner": "etch demo",
                "replacement_key": "demo-footprints-sensor", "object_ids": symbols("SENSOR")}]
book = {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
  "project": {"project_ref": "ETCH-DEMO-USB-LDO", "page_key": "TOP", "doc_name": "Power.SchDoc"},
  "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("USB-C input and 3.3 V regulator", 1)},
  "objects": objs["TOP"], "provisional": prov_top,
  "children": [{"id": "sensor", "page_key": "SENSOR", "doc_name": "Sensor.SchDoc",
                "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("I2C temperature sensor", 2)}, "objects": objs["SENSOR"], "provisional": prov_sensor}],
  "apply_order": ["SENSOR", "TOP"], "harness_definitions": [],
  "expected_netlist": [{"net": k, "members": sorted(v), "scope": "project"} for k, v in sorted(nets.items())],
  "bindings": {"schlib_content_hash": sys.argv[2], "prior_sheet_state": "new", "prior_project_state": "new", "prior_children": {"sensor": "new"}}}
json.dump(book, open(sys.argv[1], "w"), indent=1)
print(len(objs["TOP"]), len(objs["SENSOR"]), len(nets))
