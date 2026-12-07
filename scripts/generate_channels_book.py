#!/usr/bin/env python3
"""Sheet book for the multi-channel demo: a supply header (top) and one LED indicator channel (child sheet).

The top sheet places the channel sheet symbol as a plain hierarchical sheet ("CH") fed with +3V3 through a sheet entry
(so the project compiles hierarchically and each channel keeps its own LED_A and IN nets); `etch channels apply` then turns
it into Repeat(CH,1,2), so the same child sheet becomes two channels. Each channel is a status LED with its series
resistor, lit by an open-drain sink on the channel's own input test point.

Coordinates in mil on a 100 mil grid; the plan stores tcoord (1 mil = 10000). Wire ends at pins are computed from the
demo library (EtchDemo.desired.json), as in generate_demo_book.py.

Usage: python3 scripts/generate_channels_book.py examples/demo-channels/EtchChannels.book.json <schlib content hash>
"""
import json
import sys
from pathlib import Path

M = 10000
ROOT = Path(__file__).resolve().parents[1]
_LIB = json.loads((ROOT / "examples/demo-usb-ldo/EtchDemo.desired.json").read_text())
_DIR = {"0 Degrees": (1, 0), "90 Degrees": (0, 1), "180 Degrees": (-1, 0), "270 Degrees": (0, -1)}


def _mil(v): return int(round(float(str(v).replace("mil", ""))))


PINS = {}
for _r in _LIB["resources"]:
    for _p in _r["spec"]["primitives"]:
        if _p["kind"] == "pin":
            _x, _y = map(_mil, _p["at"]); _l = _mil(_p["length"]); _dx, _dy = _DIR[_p["orientation"]]
            PINS[(_r["name"], _p["designator"])] = (_x + _l * _dx, _y + _l * _dy)

objs = {"TOP": [], "CH": []}
nets = {}
placed = {}
cur = None


def page(k):
    global cur
    cur = k


def p(x, y): return {"x": x * M, "y": y * M}
def net(name, *members): nets.setdefault(name, []).extend(members)
def m(page_key, ref): return f"sheet:{page_key}::{ref}"
def _turn(x, y, rot): return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot % 360]


def pin(ref, designator):
    lib, x0, y0, rot = placed[(cur, ref)]
    x, y = _turn(*PINS[(lib, designator)], rot)
    return (x0 + x, y0 + y)


def sym(id_, lib, des, x, y, rot=0, comment=None):
    placed[(cur, des)] = (lib, x, y, rot)
    o = {"kind": "symbol", "id": id_, "lib_ref": lib, "designator": des, "at": p(x, y), "rotation": rot}
    if comment:
        o["comment"] = comment
    objs[cur].append(o)


def wire(id_, *pts): objs[cur].append({"kind": "wire", "id": id_, "vertices": [p(*q) for q in pts]})
def junction(x, y): objs[cur].append({"kind": "junction", "at": p(x, y)})
def text(id_, v, x, y, size=100): objs[cur].append({"kind": "text", "id": id_, "value": v, "at": p(x, y), "font_size_mil": size})
def label(id_, name, x, y): objs[cur].append({"kind": "net_label", "id": id_, "net": name, "at": p(x, y)})
def port(id_, name, io, x, y, side, width=600):
    objs[cur].append({"kind": "port", "id": id_, "name": name, "io_type": io, "at": p(x, y), "side": side, "width": width * M})


def pwr(id_, name, x, y, gnd=False):
    objs[cur].append({"kind": "power_port", "id": id_, "net": name, "style": "power_gnd" if gnd else "bar", "at": p(x, y), "rotation": 270 if gnd else 90})


def gnd_stub(id_, at):
    x, y = at; wire(id_, (x, y), (x, y - 100)); pwr(id_ + "P", "GND", x, y - 100, True)


def rail_stub(id_, name, at):
    x, y = at; wire(id_, (x, y), (x, y + 100)); pwr(id_ + "P", name, x, y + 100)


# ---------------- TOP: supply header and the channel sheet symbol ----------------
page("TOP")
text("T-SUPPLY", "3.3 V SUPPLY INPUT", 800, 6700)
# The header's pins point left (as in the demo board): the supply ports sit left of it.
sym("J1", "HDR_1X2", "J1", 2000, 5700, comment="Header 1x2")
v1, g1 = pin("J1", "1"), pin("J1", "2")
wire("W-J1P", v1, (v1[0] - 300, v1[1]), (v1[0] - 300, v1[1] + 200)); pwr("P-3V3", "+3V3", v1[0] - 300, v1[1] + 200)
wire("W-J1G", g1, (g1[0] - 300, g1[1]), (g1[0] - 300, g1[1] - 200)); pwr("P-GND", "GND", g1[0] - 300, g1[1] - 200, True)
# The channel sheet symbol sits right of the supply; +3V3 enters through its sheet entry (300 mil below the top edge).
text("T-CH", "LED INDICATOR CHANNELS (ONE SHEET, REPEATED)", 3600, 6700)
objs["TOP"].append({"kind": "sheet_symbol", "id": "CH", "at": p(4000, 5100), "size": {"w": 1500 * M, "h": 700 * M},
                    "designator": "CH", "file_name": "Channel.SchDoc", "child_sheet": "channel", "entries": [
    {"id": "E-3V3", "name": "+3V3", "side": "left", "offset": 300 * M, "io_type": "input"}]})
wire("W-E3V3", (4000, 5500), (3600, 5500), (3600, 5700)); pwr("P-3V3E", "+3V3", 3600, 5700)
T = "TOP"
net("+3V3", m(T, "J1.1"))
net("GND", m(T, "J1.2"))

# ---------------- CH: one LED indicator, lit by an open-drain sink on its input test point ----------------
page("CH")
text("C-T", "LED INDICATOR CHANNEL", 800, 6700)
text("C-N", "Pull IN low (open drain, 10 mA) to light the LED.", 800, 6450, 80)
sym("R1", "RES", "R1", 4200, 5200, 90, "330R")
sym("D1", "LED", "D1", 4200, 4500, 270, "Green")
r2 = pin("R1", "2")
port("C-P3V3", "+3V3", "input", r2[0] - 1200, r2[1] + 300, "left")
wire("C-R1P", r2, (r2[0], r2[1] + 300), (r2[0] - 600, r2[1] + 300))
wire("C-LED", pin("R1", "1"), pin("D1", "1")); label("C-LEDA", "LED_A", pin("R1", "1")[0], pin("R1", "1")[1] - 100)
# The channel input is a test point for the external open-drain sink.
sym("TP1", "TP", "TP1", 5400, 3600, 270, "IN")
k, i = pin("D1", "2"), pin("TP1", "1")
wire("C-IN", k, (k[0], i[1]), i); label("C-INL", "IN", k[0] + 400, i[1])
sym("TP2", "TP", "TP2", 5400, 3200, 270, "GND")  # ground reference for the external driver, next to IN
g = pin("TP2", "1")
wire("C-TP2G", g, (g[0] - 300, g[1]), (g[0] - 300, g[1] - 200)); pwr("C-TP2GP", "GND", g[0] - 300, g[1] - 200, True)
C = "CH"
net("+3V3", m(C, "R1.2"))
net("LED_A", m(C, "R1.1"), m(C, "D1.1"))
net("IN", m(C, "D1.2"), m(C, "TP1.1"))
net("GND", m(C, "TP2.1"))


def title(sheet_title, number):
    return {"Title": sheet_title, "DocumentNumber": "ETCH-DEMO-002", "Revision": "A", "SheetNumber": str(number), "SheetTotal": "2", "DrawnBy": "etch"}


book = {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
        "project": {"project_ref": "ETCH-DEMO-CHANNELS", "page_key": "TOP", "doc_name": "Top.SchDoc"},
        "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("Supply and LED indicator channels", 1)},
        "objects": objs["TOP"], "provisional": [],
        "children": [{"id": "channel", "page_key": "CH", "doc_name": "Channel.SchDoc",
                      "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("LED indicator channel", 2)},
                      "objects": objs["CH"], "provisional": []}],
        "apply_order": ["CH", "TOP"], "harness_definitions": [],
        "expected_netlist": [{"net": k, "members": sorted(v), "scope": "project"} for k, v in sorted(nets.items())],
        "bindings": {"schlib_content_hash": sys.argv[2], "prior_sheet_state": "new", "prior_project_state": "new", "prior_children": {"channel": "new"}}}
if __name__ == "__main__":
    Path(sys.argv[1]).parent.mkdir(parents=True, exist_ok=True)
    Path(sys.argv[1]).write_text(json.dumps(book, indent=1) + "\n")
    print(len(objs["TOP"]), len(objs["CH"]), len(nets))
