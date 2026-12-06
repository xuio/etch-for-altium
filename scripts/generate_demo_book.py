#!/usr/bin/env python3
"""Sheet book for the public demo: USB-C 5 V -> 3.3 V LDO (top) + I2C temperature sensor (child).
Coordinates in mil on a 100 mil grid; the plan stores tcoord (1 mil = 10000)."""
import json, sys
M = 10000
def p(x, y): return {"x": x * M, "y": y * M}
objs = {"TOP": [], "SENSOR": []}
nets = {}
def net(name, *members):
    nets.setdefault(name, []).extend(members)
cur = None
def page(k):
    global cur; cur = k
def sym(id_, lib, des, x, y, rot=0, comment=None):
    o = {"kind": "symbol", "id": id_, "lib_ref": lib, "designator": des, "at": p(x, y), "rotation": rot}
    if comment: o["comment"] = comment
    objs[cur].append(o)
def wire(id_, *pts): objs[cur].append({"kind": "wire", "id": id_, "vertices": [p(*q) for q in pts]})
def junction(x, y): objs[cur].append({"kind": "junction", "at": p(x, y)})
def pwr(id_, name, x, y, gnd=False):
    objs[cur].append({"kind": "power_port", "id": id_, "net": name, "style": "power_gnd" if gnd else "bar", "at": p(x, y), "rotation": 270 if gnd else 90})
def label(id_, name, x, y, rot=0):
    o = {"kind": "net_label", "id": id_, "net": name, "at": p(x, y)}
    if rot: o["rotation"] = rot
    objs[cur].append(o)
def noerc(x, y): objs[cur].append({"kind": "no_erc", "at": p(x, y)})
def text(id_, v, x, y, size=100): objs[cur].append({"kind": "text", "id": id_, "value": v, "at": p(x, y), "font_size_mil": size})
def m(page_key, ref): return f"sheet:{page_key}::{ref}"

# ---------------- TOP: power ----------------
page("TOP")
text("T-POWER", "USB-C INPUT AND 3.3 V REGULATOR", 1300, 6200)
sym("J1", "USB_C_POWER", "J1", 1500, 5000, comment="USB-C receptacle")
wire("W-VBUS", (2000, 5200), (3000, 5200), (3500, 5200)); label("L-VBUS", "VBUS", 3000, 5200)                       # VBUS -> LDO VIN
sym("C1", "CAP", "C1", 2800, 4900, 90, "10uF 10V")
wire("W-C1", (2800, 5100), (2800, 5200)); junction(2800, 5200)
wire("W-C1G", (2800, 4700), (2800, 4600)); pwr("P-C1G", "GND", 2800, 4600, True)
wire("W-GND1", (2000, 4900), (2100, 4900), (2100, 4500)); pwr("P-J1G", "GND", 2100, 4500, True)
wire("W-SHLD", (2000, 4800), (2100, 4800)); junction(2100, 4800)
wire("W-CC2", (2000, 5000), (2200, 5000), (2200, 4700), (2200, 4400)); label("L-CC2", "CC2", 2200, 4700, 90)
sym("R2", "RES", "R2", 2200, 4200, 90, "5.1k")
wire("W-R2G", (2200, 4000), (2200, 3900)); pwr("P-R2G", "GND", 2200, 3900, True)
wire("W-CC1", (2000, 5100), (2500, 5100), (2500, 4700), (2500, 4400)); label("L-CC1", "CC1", 2500, 4700, 90)
sym("R1", "RES", "R1", 2500, 4200, 90, "5.1k")
wire("W-R1G", (2500, 4000), (2500, 3900)); pwr("P-R1G", "GND", 2500, 3900, True)
sym("U1", "LDO_3V3_SOT23-5", "U1", 4000, 5100, comment="AP2112K-3.3")
wire("W-EN", (3500, 5000), (3300, 5000), (3300, 5200)); junction(3300, 5200)
noerc(4500, 5000)
wire("W-U1G", (4000, 4700), (4000, 4600)); pwr("P-U1G", "GND", 4000, 4600, True)
wire("W-3V3", (4500, 5200), (6000, 5200), (6000, 5000))
sym("C2", "CAP", "C2", 5000, 4900, 90, "10uF 10V")
wire("W-C2", (5000, 5100), (5000, 5200)); junction(5000, 5200)
wire("W-C2G", (5000, 4700), (5000, 4600)); pwr("P-C2G", "GND", 5000, 4600, True)
wire("W-3V3P", (5500, 5200), (5500, 5400)); junction(5500, 5200); pwr("P-3V3A", "+3V3", 5500, 5400)
sym("R3", "RES", "R3", 6000, 4800, 90, "1k")
wire("W-LED", (6000, 4600), (6000, 4500), (6000, 4400)); label("L-LEDA", "LED_A", 6000, 4500, 90)
sym("D1", "LED", "D1", 6000, 4200, 270, "Green")
wire("W-D1G", (6000, 4000), (6000, 3900)); pwr("P-D1G", "GND", 6000, 3900, True)
text("T-OUT", "3.3 V OUTPUT", 6900, 5600, 80)
sym("J2", "HDR_1X2", "J2", 7300, 5100, comment="Header 1x2")
wire("W-J2P", (7100, 5200), (6800, 5200), (6800, 5400)); pwr("P-3V3B", "+3V3", 6800, 5400)
wire("W-J2G", (7100, 5000), (6800, 5000), (6800, 4800)); pwr("P-J2G", "GND", 6800, 4800, True)
# I2C host header and the sensor sheet
text("T-I2C", "I2C HOST CONNECTOR", 1300, 3300, 80)
sym("J3", "HDR_1X6", "J3", 1500, 2500, comment="Header 1x6")
wire("W-J3P", (1700, 2700), (2000, 2700), (2000, 2900)); pwr("P-3V3C", "+3V3", 2000, 2900)
wire("W-SDA", (1700, 2600), (3000, 2600))
wire("W-SCL", (1700, 2500), (3000, 2500))
wire("W-ALERT", (1700, 2400), (3000, 2400))
wire("W-J3G", (1700, 2300), (2000, 2300), (2000, 2100)); pwr("P-J3G", "GND", 2000, 2100, True)
noerc(1700, 2200)
objs["TOP"].append({"kind": "sheet_symbol", "id": "SENSOR", "at": p(3000, 1900), "size": {"w": 1500 * M, "h": 1000 * M},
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
text("S-T", "I2C TEMPERATURE SENSOR", 1300, 6200)
objs[cur].append({"kind": "port", "id": "PORT-SDA", "name": "SDA", "io_type": "bidirectional", "at": p(2500, 4200), "side": "left", "width": 600 * M})
objs[cur].append({"kind": "port", "id": "PORT-SCL", "name": "SCL", "io_type": "input", "at": p(2500, 3900), "side": "left", "width": 600 * M})
objs[cur].append({"kind": "port", "id": "PORT-ALERT", "name": "ALERT", "io_type": "output", "at": p(6800, 4200), "side": "right", "width": 600 * M})
sym("U2", "TEMP_SENSOR_I2C", "U2", 5000, 4000, comment="LM75B")
wire("S-SDA", (2500, 4200), (3000, 4200), (4400, 4200))
wire("S-SCL", (2500, 3900), (3000, 3900), (3600, 3900), (3600, 4100), (4400, 4100))
wire("S-ADDR", (4400, 3900), (4200, 3900), (4200, 3500)); pwr("S-ADDRG", "GND", 4200, 3500, True)
wire("S-A1", (4400, 3800), (4200, 3800)); junction(4200, 3800)
wire("S-A2", (4400, 3700), (4200, 3700)); junction(4200, 3700)
wire("S-VDD", (5000, 4500), (5000, 5100)); pwr("S-3V3A", "+3V3", 5000, 5100)
wire("S-C3", (5000, 4900), (5500, 4900)); junction(5000, 4900)
sym("C3", "CAP", "C3", 5500, 4700, 90, "100nF 16V")
wire("S-C3G", (5500, 4500), (5500, 4400)); pwr("S-C3GP", "GND", 5500, 4400, True)
wire("S-GND", (5000, 3400), (5000, 3300)); pwr("S-U2G", "GND", 5000, 3300, True)
wire("S-OS", (5600, 4200), (6800, 4200))
sym("R6", "RES", "R6", 6200, 4600, 90, "10k")
wire("S-R6", (6200, 4400), (6200, 4200)); junction(6200, 4200)
wire("S-R6P", (6200, 4800), (6200, 5000)); pwr("S-3V3B", "+3V3", 6200, 5000)
# pull-ups as their own group, joined by net labels
text("S-PU", "I2C PULL-UPS", 2400, 5800, 80)
sym("R4", "RES", "R4", 2800, 5200, 90, "4.7k"); sym("R5", "RES", "R5", 3300, 5200, 90, "4.7k")
wire("S-PUP", (2800, 5400), (2800, 5600), (3300, 5600), (3300, 5400)); junction(3000, 5600)
wire("S-PUPP", (3000, 5600), (3000, 5700)); pwr("S-3V3C", "+3V3", 3000, 5700)
wire("S-R4", (2800, 5000), (2800, 4800)); label("L-SDA", "SDA", 2800, 4800)
wire("S-R5", (3300, 5000), (3300, 4800)); label("L-SCL", "SCL", 3300, 4800)
label("L-SDA2", "SDA", 3000, 4200); label("L-SCL2", "SCL", 3000, 3900)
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

title = {"Title": "USB-C 3.3 V supply with I2C temperature sensor", "Project": "etch demo", "Revision": "A",
         "SheetTotal": "2", "GeneratedBy": "etch sheet book", "Date": "2026-12-06"}
def symbols(k): return [o["id"] for o in objs[k] if o["kind"] == "symbol"]
prov_top = [{"id": "FOOTPRINTS-TOP", "reason": "Footprints are linked in the board step; SCL is driven by the off-board I2C host on J3",
             "owner": "etch demo", "replacement_key": "demo-footprints-top", "object_ids": symbols("TOP")}]
prov_sensor = [{"id": "FOOTPRINTS-SENSOR", "reason": "Footprints are linked in the board step", "owner": "etch demo",
                "replacement_key": "demo-footprints-sensor", "object_ids": symbols("SENSOR")}]
book = {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
  "project": {"project_ref": "ETCH-DEMO-USB-LDO", "page_key": "TOP", "doc_name": "Power.SchDoc"},
  "sheet": {"format": "A4", "orientation": "landscape"},  # title block: SHEET_TITLE_BLOCK_NOT_PROMOTED; set as project parameters
  "objects": objs["TOP"], "provisional": prov_top,
  "children": [{"id": "sensor", "page_key": "SENSOR", "doc_name": "Sensor.SchDoc",
                "sheet": {"format": "A4", "orientation": "landscape"}, "objects": objs["SENSOR"], "provisional": prov_sensor}],
  "apply_order": ["SENSOR", "TOP"], "harness_definitions": [],
  "expected_netlist": [{"net": k, "members": sorted(v), "scope": "project"} for k, v in sorted(nets.items())],
  "bindings": {"schlib_content_hash": sys.argv[2], "prior_sheet_state": "new", "prior_project_state": "new", "prior_children": {"sensor": "new"}}}
json.dump(book, open(sys.argv[1], "w"), indent=1)
print(len(objs["TOP"]), len(objs["SENSOR"]), len(nets))
