#!/usr/bin/env python3
"""Sheet book for the four-channel audio test board: a top sheet (3.3 V input, power LED, mid-rail reference) and
one line-buffer channel (child sheet) that `schematic.channels.apply` repeats four times (Repeat(CH,1,4)).

Each channel is an AC-coupled non-inverting buffer with a gain of 2 around a single op amp biased at the mid-rail
reference VREF: input header, coupling capacitor, bias resistor, op amp with its feedback pair, output resistor,
output coupling capacitor and output header. VREF enters each channel through a sheet entry; +3V3 and GND are
power ports.

Coordinates in mil on a 100 mil grid; the plan stores tcoord (1 mil = 10000). Wire ends at pins are computed from
EtchAudio.desired.json (generate_library.py).

Usage: python3 generate_book.py <out.book.json> <schlib content hash>
"""
import json
import sys
from pathlib import Path

M = 10000
HERE = Path(__file__).resolve().parent
_LIB = json.loads((HERE / "EtchAudio.desired.json").read_text())
_DIR = {"0 Degrees": (1, 0), "90 Degrees": (0, 1), "180 Degrees": (-1, 0), "270 Degrees": (0, -1)}
DOC = "ETCH-TEST-AUDIO4"


def _mil(v): return int(round(float(str(v).replace("mil", ""))))


PINS = {}
for _r in _LIB["resources"]:
    for _p in _r["spec"]["primitives"]:
        if _p["kind"] == "pin":
            _x, _y = map(_mil, _p["at"]); _l = _mil(_p["length"]); _dx, _dy = _DIR[_p["orientation"]]
            PINS[(_r["name"], _p["designator"])] = (_x + _l * _dx, _y + _l * _dy)

objs = {"TOP": [], "CH": []}
nets: dict = {}
placed: dict = {}
cur = "TOP"


def p(x, y): return {"x": x * M, "y": y * M}
def _turn(x, y, rot): return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot % 360]


def pin(ref, designator):
    lib, x0, y0, rot = placed[(cur, ref)]
    x, y = _turn(*PINS[(lib, designator)], rot)
    return (x0 + x, y0 + y)


def sym(lib, des, x, y, rot=0, comment=None):
    placed[(cur, des)] = (lib, x, y, rot)
    o = {"kind": "symbol", "id": f"{cur}-{des}", "lib_ref": lib, "designator": des, "at": p(x, y), "rotation": rot}
    if comment:
        o["comment"] = comment
    objs[cur].append(o)


def wire(id_, *pts): objs[cur].append({"kind": "wire", "id": id_, "vertices": [p(*q) for q in pts]})
def junction(x, y): objs[cur].append({"kind": "junction", "at": p(x, y)})
def text(id_, v, x, y, size=100): objs[cur].append({"kind": "text", "id": id_, "value": v, "at": p(x, y), "font_size_mil": size})
def noerc(x, y): objs[cur].append({"kind": "no_erc", "at": p(x, y)})
def label(id_, name, x, y): objs[cur].append({"kind": "net_label", "id": id_, "net": name, "at": p(x, y)})


def port(id_, name, io, x, y, side, width=600):
    objs[cur].append({"kind": "port", "id": id_, "name": name, "io_type": io, "at": p(x, y), "side": side, "width": width * M})


def pwr(id_, name, x, y, gnd=False):
    objs[cur].append({"kind": "power_port", "id": id_, "net": name, "style": "power_gnd" if gnd else "bar", "at": p(x, y),
                      "rotation": 270 if gnd else 90})


def gnd_stub(id_, at):
    x, y = at; wire(id_, (x, y), (x, y - 100)); pwr(id_ + "P", "GND", x, y - 100, True)


def rail_stub(id_, at):
    x, y = at; wire(id_, (x, y), (x, y + 100)); pwr(id_ + "P", "+3V3", x, y + 100)


def net(name, *members): nets.setdefault(name, []).extend(f"sheet:{cur}::{m}" for m in members)


# ---------------- TOP: 3.3 V input, bulk capacitor, power LED, VREF divider, channel sheet symbol ----------------
cur = "TOP"
text("T-IN", "3.3 V INPUT", 800, 6700)
sym("HDR_1X2", "X1", 2000, 5700, comment="Header 1x2")
v1, g1 = pin("X1", "1"), pin("X1", "2")
wire("W-X1P", v1, (v1[0] - 300, v1[1]), (v1[0] - 300, v1[1] + 200)); pwr("P-X1P", "+3V3", v1[0] - 300, v1[1] + 200)
wire("W-X1G", g1, (g1[0] - 300, g1[1]), (g1[0] - 300, g1[1] - 200)); pwr("P-X1G", "GND", g1[0] - 300, g1[1] - 200, True)
sym("CAP", "C1", 1500, 4400, 90, "10uF")
rail_stub("W-C1P", pin("C1", "2")); gnd_stub("W-C1G", pin("C1", "1"))
text("T-LED", "POWER", 3300, 5400, 80)
sym("RES", "R1", 3800, 4600, 90, "1k")
sym("LED", "LED1", 3800, 3900, 270, "Green")
rail_stub("W-R1P", pin("R1", "2"))
wire("W-LED", pin("R1", "1"), pin("LED1", "1")); label("L-LED", "LED_A", 3800, 4200)
gnd_stub("W-LEDG", pin("LED1", "2"))
text("T-REF", "MID-RAIL REFERENCE", 4500, 5400, 80)
sym("RES", "R2", 4800, 4800, 90, "10k")
sym("RES", "R3", 4800, 4000, 90, "10k")
sym("CAP", "C2", 5400, 4000, 90, "10uF")
rail_stub("W-R2P", pin("R2", "2")); gnd_stub("W-R3G", pin("R3", "1")); gnd_stub("W-C2G", pin("C2", "1"))
wire("W-DIV", pin("R2", "1"), (4800, 4400), pin("R3", "2"))
wire("W-REF", (4800, 4400), (5400, 4400), (6200, 4400)); junction(4800, 4400)
wire("W-C2R", pin("C2", "2"), (5400, 4400)); junction(5400, 4400)
label("L-REF", "VREF", 5700, 4400)
text("T-CH", "LINE BUFFER CHANNELS (ONE SHEET, REPEATED)", 6000, 5400, 80)
objs["TOP"].append({"kind": "sheet_symbol", "id": "CH", "at": p(6200, 3900), "size": {"w": 1800 * M, "h": 800 * M},
                    "designator": "CH", "file_name": "Channel.SchDoc", "child_sheet": "channel", "entries": [
    {"id": "E-REF", "name": "VREF", "side": "left", "offset": 300 * M, "io_type": "input"}]})
net("+3V3", "X1.1", "C1.2", "R1.2", "R2.2")
net("GND", "X1.2", "C1.1", "LED1.2", "R3.1", "C2.1")
net("LED_A", "R1.1", "LED1.1")
net("VREF", "R2.1", "R3.2", "C2.2")

# ---------------- CH: AC-coupled non-inverting buffer, gain 2, biased at VREF ----------------
cur = "CH"
text("C-T", "LINE BUFFER CHANNEL", 800, 6700)
text("C-N", "AC coupled, gain 2 (R6/R5), biased at VREF.", 800, 6450, 80)
sym("AUDIO_IN", "X2", 1000, 4800, comment="Input")
sym("CAP", "C3", 2400, 4700, 0, "1uF")
sym("RES", "R4", 3200, 4300, 90, "100k")
sym("OPAMP_SOT23-5", "U1", 5000, 5000, comment="TLV9061")
sym("RES", "R5", 3800, 3800, 0, "10k")
sym("RES", "R6", 5400, 3800, 0, "10k")
sym("CAP", "C5", 4000, 5400, 90, "100nF")
sym("RES", "R7", 6900, 4900, 0, "100R")
sym("CAP", "C4", 7700, 4900, 0, "10uF")
sym("AUDIO_OUT", "X3", 8700, 5000, comment="Output")
sig, g = pin("X2", "1"), pin("X2", "2")
wire("C-IN", sig, pin("C3", "1")); label("C-INL", "IN", 1900, 4700)
wire("C-X2G", g, (g[0] + 200, g[1]), (g[0] + 200, g[1] - 300)); pwr("C-X2GP", "GND", g[0] + 200, g[1] - 300, True)
wire("C-INP", pin("C3", "2"), (3200, 4700), pin("U1", "3")); junction(3200, 4700); label("C-INPL", "INP", 3800, 4700)
wire("C-R4", (3200, 4700), pin("R4", "2"))
fb = pin("U1", "4")
wire("C-FB", fb, (4400, fb[1]), (4400, 3800)); junction(4400, 3800); label("C-FBL", "FB", 4400, 4200)
wire("C-R5", pin("R5", "2"), (4400, 3800), pin("R6", "1"))
vm = pin("U1", "2")
wire("C-VM", vm, (vm[0] - 200, vm[1]), (vm[0] - 200, vm[1] - 200)); pwr("C-VMP", "GND", vm[0] - 200, vm[1] - 200, True)
vp = pin("U1", "5")
wire("C-VP", vp, (vp[0] - 200, vp[1]), (vp[0] - 200, 5600), (vp[0] - 200, 5800)); pwr("C-VPP", "+3V3", vp[0] - 200, 5800)
wire("C-C5", pin("C5", "2"), (vp[0] - 200, 5600)); junction(vp[0] - 200, 5600)
gnd_stub("C-C5G", pin("C5", "1"))
out = pin("U1", "1")
wire("C-OUT", out, (6400, out[1]), pin("R7", "1")); junction(6400, out[1]); label("C-AMPL", "AMP", 6300, out[1])
wire("C-R6", pin("R6", "2"), (6400, 3800), (6400, out[1]))
wire("C-OR", pin("R7", "2"), pin("C4", "1")); label("C-ORL", "OUTR", 7300, 4900)
osig, og = pin("X3", "1"), pin("X3", "2")
wire("C-OUTX", pin("C4", "2"), osig); label("C-OUTL", "OUT", 8200, 4900)
wire("C-X3G", og, (og[0] - 200, og[1]), (og[0] - 200, og[1] - 200)); pwr("C-X3GP", "GND", og[0] - 200, og[1] - 200, True)
port("C-REF", "VREF", "input", 2000, 3400, "left")
wire("C-REFW", (2600, 3400), (3200, 3400), (3600, 3400), pin("R5", "1")); junction(3200, 3400)
wire("C-R4R", pin("R4", "1"), (3200, 3400))
# The op amp inputs are driven through passives (C3 from the external source, R6 from the output): No ERC.
noerc(4200, 4700); noerc(4400, 4000)
net("IN", "X2.1", "C3.1")
net("INP", "C3.2", "R4.2", "U1.3")
net("FB", "U1.4", "R5.2", "R6.1")
net("AMP", "U1.1", "R6.2", "R7.1")
net("OUTR", "R7.2", "C4.1")
net("OUT", "C4.2", "X3.1")
net("VREF", "R4.1", "R5.1")
net("+3V3", "U1.5", "C5.2")
net("GND", "X2.2", "U1.2", "C5.1", "X3.2")


def title(sheet_title, number):
    return {"Title": sheet_title, "DocumentNumber": DOC, "Revision": "A", "SheetNumber": str(number), "SheetTotal": "2",
            "DrawnBy": "etch"}


def book(content_hash: str) -> dict:
    return {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
            "project": {"project_ref": DOC, "page_key": "TOP", "doc_name": "Top.SchDoc"},
            "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("Four-channel line buffer", 1)},
            "objects": objs["TOP"], "provisional": [],
            "children": [{"id": "channel", "page_key": "CH", "doc_name": "Channel.SchDoc",
                          "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("Line buffer channel", 2)},
                          "objects": objs["CH"], "provisional": []}],
            "apply_order": ["CH", "TOP"], "harness_definitions": [],
            "expected_netlist": [{"net": k, "members": sorted(v), "scope": "project"} for k, v in sorted(nets.items())],
            "bindings": {"schlib_content_hash": content_hash, "prior_sheet_state": "new", "prior_project_state": "new",
                         "prior_children": {"channel": "new"}}}


if __name__ == "__main__":
    Path(sys.argv[1]).write_text(json.dumps(book(sys.argv[2]), indent=1) + "\n")
    print(len(objs["TOP"]), len(objs["CH"]), len(nets))
