#!/usr/bin/env python3
"""Sheet book for the mixed-signal 4-layer test board (examples/test-boards/mixsig-4l).

Four A4 sheets: Main (MCU, USB-C, crystal, SWD and three sheet symbols), Power (buck), Ethernet (ENC28J60, RJ45 jack)
and Analog (input divider, op-amp buffer, anti-alias filter, analog supply filter). Coordinates in mil on a 100 mil
grid; wire ends at pins are computed from the library (MixSig.desired.json). Signals between parts are joined by
net labels on short stubs, supplies by power ports; sheet-to-sheet signals use sheet entries and ports.

Usage: generate_mixsig_book.py <out.json> <schlib content hash>
"""
import json
import sys
from pathlib import Path

M = 10000
ROOT = Path(__file__).resolve().parents[1]
LIB = json.loads((ROOT / "examples/test-boards/mixsig-4l/MixSig.desired.json").read_text())
DIRS = {"0 Degrees": (1, 0), "90 Degrees": (0, 1), "180 Degrees": (-1, 0), "270 Degrees": (0, -1)}


def _mil(v):
    return int(round(float(str(v).replace("mil", ""))))


PINS = {}
for _r in LIB["resources"]:
    for _p in _r["spec"]["primitives"]:
        if _p["kind"] == "pin":
            _x, _y = map(_mil, _p["at"]); _l = _mil(_p["length"]); _dx, _dy = DIRS[_p["orientation"]]
            PINS[(_r["name"], _p["designator"])] = (_x + _l * _dx, _y + _l * _dy)

objs, nets, placed, cur = {}, {}, {}, [None]
used = set()
_n = [0]


def nid(prefix):
    _n[0] += 1
    return f"{prefix}{_n[0]}"


def p(x, y):
    return {"x": x * M, "y": y * M}


def page(k):
    cur[0] = k
    objs.setdefault(k, [])


def add(o):
    objs[cur[0]].append(o)


def member(ref, pin_):
    return f"sheet:{cur[0]}::{ref}.{pin_}"


def connect(net, ref, pin_):
    nets.setdefault(net, []).append(member(ref, pin_))
    used.add((cur[0], ref, pin_))


def _turn(x, y, rot):
    return {0: (x, y), 90: (-y, x), 180: (-x, -y), 270: (y, -x)}[rot % 360]


def pin(ref, des):
    lib, x0, y0, rot = placed[(cur[0], ref)]
    x, y = _turn(*PINS[(lib, des)], rot)
    return (x0 + x, y0 + y)


def sym(lib, des, x, y, rot=0, comment=None):
    placed[(cur[0], des)] = (lib, x, y, rot)
    o = {"kind": "symbol", "id": des, "lib_ref": lib, "designator": des, "at": p(x, y), "rotation": rot}
    if comment:
        o["comment"] = comment
    add(o)


def wire(*pts):
    add({"kind": "wire", "id": nid("W"), "vertices": [p(*q) for q in pts]})


def junction(x, y):
    add({"kind": "junction", "at": p(x, y)})


def pwr(name, x, y, gnd=False):
    add({"kind": "power_port", "id": nid("P"), "net": name, "style": "power_gnd" if gnd else "bar", "at": p(x, y),
         "rotation": 270 if gnd else 90})


def label_at(name, x, y):
    add({"kind": "net_label", "id": nid("L"), "net": name, "at": p(x, y)})


def text(v, x, y):
    add({"kind": "text", "id": nid("T"), "value": v, "at": p(x, y), "font_size_mil": 100})


def width(name):
    return 70 * len(name)


def stub_len(name):
    return -(-(width(name) + 200) // 100) * 100


def lab(ref, des, net, side=None):
    """Net label on a horizontal stub out of a pin (left pins: stub to the left, text reads toward the pin)."""
    x, y = pin(ref, des)
    lib, x0, _, rot = placed[(cur[0], ref)]
    left = side == "left" if side else x < x0 + 1
    length = stub_len(net)
    if left:
        wire((x, y), (x - length, y)); label_at(net, x - length + 100, y)
    else:
        wire((x, y), (x + length, y)); label_at(net, x + 100, y)
    connect(net, ref, des)


def rail(ref, des, net, dx=-200, up=200):
    """Supply pin: short stub sideways, then up to a power port."""
    x, y = pin(ref, des)
    wire((x, y), (x + dx, y), (x + dx, y + up)); pwr(net, x + dx, y + up)
    connect(net, ref, des)


def ground(ref, des, dx=-200, down=200):
    x, y = pin(ref, des)
    wire((x, y), (x + dx, y), (x + dx, y - down)); pwr("GND", x + dx, y - down, True)
    connect("GND", ref, des)


def bus(ref, pins_, net, xb, gnd=False, reach=200):
    """Several pins of one rail on one edge: stubs to a vertical bus at xb, one port at its end."""
    pts = sorted((pin(ref, d) + (d,) for d in pins_), key=lambda t: -t[1])
    for x, y, d in pts:
        wire((x, y), (xb, y))
        connect(net, ref, d)
    top, bot = pts[0][1], pts[-1][1]
    if gnd:
        wire((xb, top), (xb, bot - reach)); pwr("GND", xb, bot - reach, True)
        tees = [y for _, y, _ in pts]
    else:
        wire((xb, bot), (xb, top + reach)); pwr(net, xb, top + reach)
        tees = [y for _, y, _ in pts]
    for y in tees:
        if (gnd and y != top) or (not gnd and y != bot):
            junction(xb, y)


def end(kind, net, x, y, sign):
    """Connection at a vertical passive's pin end (sign +1 top, -1 bottom): port or labelled stub."""
    if kind == "port":
        if net == "GND":
            wire((x, y), (x, y - 100)); pwr("GND", x, y - 100, True)
        else:
            wire((x, y), (x, y + 100)); pwr(net, x, y + 100)
    else:
        yy = y + 100 * sign
        wire((x, y), (x, yy), (x + stub_len(net), yy)); label_at(net, x + 100, yy)


def vpass(lib, ref, x, y, value, top, bottom):
    """Vertical two-pin part (pin 2 up); top/bottom = (kind, net) with kind 'port' or 'label'."""
    sym(lib, ref, x, y, 90, value)
    (tx, ty), (bx, by) = pin(ref, "2"), pin(ref, "1")
    end(top[0], top[1], tx, ty, 1); end(bottom[0], bottom[1], bx, by, -1)
    connect(top[1], ref, "2"); connect(bottom[1], ref, "1")


def noerc(ref, des):
    x, y = pin(ref, des)
    add({"kind": "no_erc", "at": p(x, y)})
    used.add((cur[0], ref, des))


def port(name, io, x, y, side, w=800):
    add({"kind": "port", "id": nid("PT"), "name": name, "io_type": io, "at": p(x, y), "side": side, "width": w * M})


def sheet_symbol(id_, x, y, w, h, file_name, child, entries):
    es = []
    for k, (name, io) in enumerate(entries):
        off = 300 + 100 * k
        es.append({"id": "E-" + name, "name": name, "side": "left", "offset": off * M, "io_type": io})
        yy = y + h - off
        wire((x, yy), (x - stub_len(name), yy)); label_at(name, x - stub_len(name) + 100, yy)
    add({"kind": "sheet_symbol", "id": id_, "at": p(x, y), "size": {"w": w * M, "h": h * M}, "designator": id_,
         "file_name": file_name, "child_sheet": child, "entries": es})


def unused_pins(lib, ref):
    for (l, d), _ in PINS.items():
        if l == lib and (cur[0], ref, d) not in used:
            noerc(ref, d)


# =============================================================== MAIN
page("MAIN")
text("USB-C", 600, 7400)
sym("USB_C_USB2", "X1", 800, 6800, comment="USB-C receptacle")
x, y = pin("X1", "1"); wire((x, y), (x + 300, y), (x + 300, y + 200)); pwr("VBUS", x + 300, y + 200); connect("VBUS", "X1", "1")
lab("X1", "6", "USB_DP"); lab("X1", "7", "USB_DM"); lab("X1", "2", "CC1"); lab("X1", "3", "CC2")
(gx, gy), (sx, sy) = pin("X1", "4"), pin("X1", "5")
wire((gx, gy), (gx + 300, gy), (gx + 300, sy - 300)); pwr("GND", gx + 300, sy - 300, True)
wire((sx, sy), (gx + 300, sy)); junction(gx + 300, sy)
connect("GND", "X1", "4"); connect("GND", "X1", "5")
vpass("RES", "R1", 800, 4600, "5.1k", ("label", "CC1"), ("port", "GND"))
vpass("RES", "R2", 1700, 4600, "5.1k", ("label", "CC2"), ("port", "GND"))
vpass("RES", "R3", 2700, 4600, "1.5k", ("port", "+3V3"), ("label", "USB_DP"))

text("8 MHz CRYSTAL", 600, 3800)
sym("CRYSTAL_4PAD", "Y1", 2300, 3500, comment="8 MHz")
lab("Y1", "1", "OSC_IN", "left"); lab("Y1", "3", "OSC_OUT", "left")
(ax, ay), (bx, by) = pin("Y1", "2"), pin("Y1", "4")
wire((ax, ay), (ax - 200, ay)); wire((bx, by), (bx - 200, by), (bx - 200, by - 200)); wire((ax - 200, ay), (ax - 200, by))
junction(ax - 200, by); pwr("GND", bx - 200, by - 200, True)
connect("GND", "Y1", "2"); connect("GND", "Y1", "4")
vpass("CAP", "C1", 800, 2100, "20pF", ("label", "OSC_IN"), ("port", "GND"))
vpass("CAP", "C2", 1900, 2100, "20pF", ("label", "OSC_OUT"), ("port", "GND"))

text("MCU", 4300, 7400)
sym("STM32F103C8T6", "U1", 4300, 7000, comment="STM32F103C8T6")
bus("U1", ["1", "24", "36", "48"], "+3V3", 4000)
x, y = pin("U1", "9"); wire((x, y), (x - 500, y), (x - 500, y + 200)); pwr("+3V3A", x - 500, y + 200); connect("+3V3A", "U1", "9")
bus("U1", ["8", "23", "35", "47"], "GND", 4000, gnd=True)
for d, n in (("7", "NRST"), ("44", "BOOT0"), ("5", "OSC_IN"), ("6", "OSC_OUT"), ("2", "LED_N")):
    lab("U1", d, n)
for d, n in (("10", "ADC_IN"), ("14", "ETH_CS"), ("15", "SPI_SCK"), ("16", "SPI_MISO"), ("17", "SPI_MOSI"),
             ("32", "USB_DM"), ("33", "USB_DP"), ("34", "SWDIO"), ("37", "SWCLK"), ("18", "ETH_INT"), ("19", "ETH_RST")):
    lab("U1", d, n)
unused_pins("STM32F103C8T6", "U1")
for i, (ref, val, rail_) in enumerate((("C3", "100nF", "+3V3"), ("C4", "100nF", "+3V3"), ("C5", "100nF", "+3V3"),
                                       ("C6", "100nF", "+3V3"), ("C7", "100nF", "+3V3A"), ("C8", "1uF", "+3V3A"))):
    vpass("CAP", ref, 3500 + 500 * i, 2400, val, ("port", rail_), ("port", "GND"))
vpass("CAP", "C9", 6600, 2400, "100nF", ("label", "NRST"), ("port", "GND"))
vpass("RES", "R4", 7600, 2400, "10k", ("label", "BOOT0"), ("port", "GND"))
sym("LED", "LED1", 8700, 3000, 270, "Green")
x, y = pin("LED1", "1"); end("port", "+3V3", x, y, 1); connect("+3V3", "LED1", "1")
sym("RES", "R5", 8700, 2400, 90, "1k")
wire(pin("LED1", "2"), pin("R5", "2")); connect("NetLED1_2", "LED1", "2"); connect("NetLED1_2", "R5", "2")
x, y = pin("R5", "1"); end("label", "LED_N", x, y, -1); connect("LED_N", "R5", "1")

sheet_symbol("POWER", 8300, 6600, 1600, 600, "Power.SchDoc", "power", [])
sheet_symbol("ETHERNET", 8300, 4600, 1600, 1200, "Ethernet.SchDoc", "ethernet",
             [("ETH_CS", "input"), ("SPI_SCK", "input"), ("SPI_MISO", "output"), ("SPI_MOSI", "input"),
              ("ETH_INT", "output"), ("ETH_RST", "input")])
sheet_symbol("ANALOG", 8300, 3700, 1600, 500, "Analog.SchDoc", "analog", [("ADC_IN", "output")])
for name in ("ETH_CS", "SPI_SCK", "SPI_MISO", "SPI_MOSI", "ETH_INT", "ETH_RST", "ADC_IN"):
    pass  # sheet entries join their label nets; members come from the child ports

text("SWD", 10000, 3700)
sym("HDR_1X5_SWD", "X2", 10700, 3400, comment="SWD header")
rail("X2", "1", "+3V3", dx=-300)
lab("X2", "2", "SWDIO"); lab("X2", "3", "SWCLK"); lab("X2", "4", "NRST")
ground("X2", "5", dx=-300)

# =============================================================== POWER
page("POWER")
text("5 V TO 3.3 V BUCK", 800, 6700)
sym("TLV62569", "U3", 4000, 5000, comment="TLV62569DBV")
vin, en, ug, sw, fb = (pin("U3", d) for d in ("4", "1", "2", "3", "5"))
wire(vin, (vin[0] - 600, vin[1]), (vin[0] - 600, vin[1] + 300)); pwr("VBUS", vin[0] - 600, vin[1] + 300)
wire(en, (en[0] - 200, en[1]), (en[0] - 200, vin[1])); junction(en[0] - 200, vin[1])
connect("VBUS", "U3", "4"); connect("VBUS", "U3", "1")
ground("U3", "2", dx=-400)
vpass("CAP", "C10", 2400, 4500, "10uF", ("port", "VBUS"), ("port", "GND"))
sym("INDUCTOR", "L1", 5400, 5000, comment="2.2uH")
wire(sw, pin("L1", "1")); label_at("SW", sw[0] + 100, sw[1]); connect("SW", "U3", "3"); connect("SW", "L1", "1")
l2 = pin("L1", "2")
wire(l2, (l2[0] + 1400, l2[1])); connect("+3V3", "L1", "2")
wire((l2[0] + 300, l2[1]), (l2[0] + 300, l2[1] + 200)); junction(l2[0] + 300, l2[1]); pwr("+3V3", l2[0] + 300, l2[1] + 200)
sym("CAP", "C11", l2[0] + 800, l2[1] - 400, 90, "22uF")
wire(pin("C11", "2"), (l2[0] + 800, l2[1])); junction(l2[0] + 800, l2[1]); connect("+3V3", "C11", "2")
x, y = pin("C11", "1"); end("port", "GND", x, y, -1); connect("GND", "C11", "1")
sym("RES", "R6", l2[0] + 1400, l2[1] - 400, 90, "100k")
wire(pin("R6", "2"), (l2[0] + 1400, l2[1])); connect("+3V3", "R6", "2")
vpass("RES", "R7", l2[0] + 1400, l2[1] - 1400, "22.1k", ("label", "FB"), ("port", "GND"))
end("label", "FB", *pin("R6", "1"), -1); connect("FB", "R6", "1")
lab("U3", "5", "FB")

# =============================================================== ETHERNET
page("ETH")
text("10BASE-T ETHERNET", 800, 7400)
sym("ENC28J60", "U2", 3500, 7000, comment="ENC28J60")
bus("U2", ["28", "15", "19", "20", "25"], "+3V3", 3100)
bus("U2", ["2", "11", "18", "21", "22"], "GND", 3100, gnd=True)
for d, name, io in (("9", "ETH_CS", "input"), ("8", "SPI_SCK", "input"), ("7", "SPI_MOSI", "input"), ("6", "SPI_MISO", "output"),
                    ("4", "ETH_INT", "output"), ("10", "ETH_RST", "input")):
    x, y = pin("U2", d)
    port(name, io, 1000, y, "left"); wire((1800, y), (x, y)); connect(name, "U2", d)
lab("U2", "23", "OSC1"); lab("U2", "24", "OSC2")
for d, n in (("17", "TPOUT+"), ("16", "TPOUT-"), ("13", "TPIN+"), ("12", "TPIN-"), ("14", "RBIAS"), ("1", "VCAP"),
             ("27", "ETH_LEDA"), ("26", "ETH_LEDB")):
    lab("U2", d, n)
unused_pins("ENC28J60", "U2")
sym("RJ45_MAG_LED", "X3", 9900, 7000, comment="RJ45 with magnetics")
for d, n in (("1", "TPOUT+"), ("2", "TPOUT-"), ("4", "ETH_TXCT"), ("3", "TPIN+"), ("6", "TPIN-"), ("5", "ETH_RXCT"),
             ("10", "LEDY_A"), ("9", "ETH_LEDB"), ("11", "LEDG_A"), ("12", "ETH_LEDA")):
    lab("X3", d, n)
bus("X3", ["8", "SH1", "SH2"], "GND", 9500, gnd=True)
unused_pins("RJ45_MAG_LED", "X3")
# terminations, centre taps, bias and LEDs (lower band)
for i, (ref, val, top, bot) in enumerate((("R8", "49.9", "TPOUT+", "ETH_TXCT"), ("R9", "49.9", "TPOUT-", "ETH_TXCT"),
                                          ("R10", "49.9", "TPIN+", "ETH_RXCT"), ("R11", "49.9", "TPIN-", "ETH_RXCT"))):
    vpass("RES", ref, 4600 + 1200 * i, 3000, val, ("label", top), ("label", bot))
vpass("CAP", "C12", 4600, 1800, "100nF", ("label", "ETH_TXCT"), ("port", "GND"))
vpass("CAP", "C13", 5800, 1800, "10nF", ("label", "ETH_RXCT"), ("port", "GND"))
sym("FERRITE", "FB2", 1000, 2300, comment="600R@100MHz")
x, y = pin("FB2", "1"); wire((x, y), (x, y + 200)); pwr("+3V3", x, y + 200); connect("+3V3", "FB2", "1")
x, y = pin("FB2", "2"); wire((x, y), (x + stub_len("ETH_TXCT"), y)); label_at("ETH_TXCT", x + 100, y); connect("ETH_TXCT", "FB2", "2")
vpass("RES", "R12", 7000, 1800, "6.04k", ("label", "RBIAS"), ("port", "GND"))
vpass("CAP", "C14", 8200, 1800, "10uF", ("label", "VCAP"), ("port", "GND"))
vpass("RES", "R13", 9400, 3000, "330", ("port", "+3V3"), ("label", "LEDY_A"))
vpass("RES", "R14", 10400, 3000, "330", ("port", "+3V3"), ("label", "LEDG_A"))
text("25 MHz", 600, 1300)
sym("CRYSTAL_4PAD", "Y2", 2400, 1200 + 800, comment="25 MHz")
lab("Y2", "1", "OSC1", "left"); lab("Y2", "3", "OSC2", "left")
(ax, ay), (bx, by) = pin("Y2", "2"), pin("Y2", "4")
wire((ax, ay), (ax - 200, ay)); wire((bx, by), (bx - 200, by), (bx - 200, by - 200)); wire((ax - 200, ay), (ax - 200, by))
junction(ax - 200, by); pwr("GND", bx - 200, by - 200, True)
connect("GND", "Y2", "2"); connect("GND", "Y2", "4")
vpass("CAP", "C15", 3200, 1000 + 1500, "18pF", ("label", "OSC1"), ("port", "GND"))
vpass("CAP", "C16", 3200 + 0, 1000 + 400, "18pF", ("label", "OSC2"), ("port", "GND"))
for i, ref in enumerate(("C17", "C18", "C19", "C20")):
    vpass("CAP", ref, 1400 + 500 * i, 4900 - 600, "100nF", ("port", "+3V3"), ("port", "GND"))

# =============================================================== ANALOG
page("ANALOG")
text("ANALOG INPUT 0..6.6 V", 600, 7400)
sym("FERRITE", "FB1", 1200, 6900, comment="600R@100MHz")
x, y = pin("FB1", "1"); wire((x, y), (x - 200, y), (x - 200, y + 200)); pwr("+3V3", x - 200, y + 200); connect("+3V3", "FB1", "1")
x, y = pin("FB1", "2"); wire((x, y), (x + 1200, y)); connect("+3V3A", "FB1", "2")
wire((x + 500, y), (x + 500, y + 200)); junction(x + 500, y); pwr("+3V3A", x + 500, y + 200)
for ref, xx, val in (("C21", x + 300, "1uF"), ("C22", x + 900, "100nF")):
    sym("CAP", ref, xx, y - 400, 90, val)
    wire(pin(ref, "2"), (xx, y)); junction(xx, y) if xx != x + 1200 else None; connect("+3V3A", ref, "2")
    a, b = pin(ref, "1"); end("port", "GND", a, b, -1); connect("GND", ref, "1")
sym("HDR_1X2", "X4", 600, 5000, comment="Analog input")
sym("MCP6001", "U4", 3800, 5200, comment="MCP6001")
ain, xg = pin("X4", "1"), pin("X4", "2")
sym("RES", "R15", ain[0] + 600, ain[1], 0, "10k")
wire(ain, pin("R15", "1")); label_at("AIN", ain[0] + 100, ain[1]); connect("AIN", "X4", "1"); connect("AIN", "R15", "1")
wire((xg[0], xg[1]), (xg[0] + 200, xg[1]), (xg[0] + 200, xg[1] - 300)); pwr("GND", xg[0] + 200, xg[1] - 300, True); connect("GND", "X4", "2")
vp = pin("U4", "3")
wire(pin("R15", "2"), vp); label_at("AFE_DIV", vp[0] - 600, vp[1]); connect("AFE_DIV", "R15", "2"); connect("AFE_DIV", "U4", "3")
for ref, xx, lib, val in (("R16", 2300, "RES", "10k"), ("C23", 2900, "CAP", "100nF")):
    sym(lib, ref, xx, vp[1] - 600, 90, val)
    wire(pin(ref, "2"), (xx, vp[1])); junction(xx, vp[1]); connect("AFE_DIV", ref, "2")
    a, b = pin(ref, "1"); end("port", "GND", a, b, -1); connect("GND", ref, "1")
rail("U4", "5", "+3V3A", dx=-100)
ground("U4", "2", dx=-100)
x, y = pin("U4", "4"); wire((x, y), (x - 200, y), (x - 200, y - 900), (x - 200 + stub_len("AFE_OUT"), y - 900))
label_at("AFE_OUT", x - 100, y - 900); connect("AFE_OUT", "U4", "4")
vo = pin("U4", "1")
sym("RES", "R17", vo[0] + 1000, vo[1], 0, "100")
wire(vo, pin("R17", "1")); label_at("AFE_OUT", vo[0] + 100, vo[1]); connect("AFE_OUT", "U4", "1"); connect("AFE_OUT", "R17", "1")
r2 = pin("R17", "2")
wire(r2, (r2[0] + 1000, r2[1])); connect("ADC_IN", "R17", "2")
sym("CAP", "C24", r2[0] + 400, r2[1] - 400, 90, "1nF")
wire(pin("C24", "2"), (r2[0] + 400, r2[1])); junction(r2[0] + 400, r2[1]); connect("ADC_IN", "C24", "2")
a, b = pin("C24", "1"); end("port", "GND", a, b, -1); connect("GND", "C24", "1")
port("ADC_IN", "output", r2[0] + 1000, r2[1], "right", 800)
vpass("CAP", "C25", 4300, 6000, "100nF", ("port", "+3V3A"), ("port", "GND"))


# --------------------------------------------------------------- book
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
for (pg, ref, d) in sorted(used):
    pass
single = {}
for (pg, ref), (lib, *_r) in placed.items():
    for (l, d) in PINS:
        if l == lib and not any(f"sheet:{pg}::{ref}.{d}" in v for v in nets.values()):
            single[f"Net{ref}_{d}"] = [f"sheet:{pg}::{ref}.{d}"]
nets.update(single)  # no-ERC pins: Altium keeps each as a one-pin net


def title(t, n):
    return {"Title": t, "DocumentNumber": "ETCH-TEST-MIXSIG-4L", "Revision": "A", "SheetNumber": str(n), "SheetTotal": "4", "DrawnBy": "etch"}


def child(id_, key, doc, t, n):
    return {"id": id_, "page_key": key, "doc_name": doc, "sheet": {"format": "A4", "orientation": "landscape", "title_block": title(t, n)},
            "objects": objs[key], "provisional": []}


book = {"schema": "org.etch.sheet-drawing-plan", "version": "0.2.0",
        "project": {"project_ref": "ETCH-TEST-MIXSIG-4L", "page_key": "MAIN", "doc_name": "Main.SchDoc"},
        "sheet": {"format": "A4", "orientation": "landscape", "title_block": title("MCU, USB-C and debug", 1)},
        "objects": objs["MAIN"], "provisional": [],
        "children": [child("power", "POWER", "Power.SchDoc", "5 V to 3.3 V buck converter", 2),
                     child("ethernet", "ETH", "Ethernet.SchDoc", "10BASE-T Ethernet", 3),
                     child("analog", "ANALOG", "Analog.SchDoc", "Analog front end", 4)],
        "apply_order": ["POWER", "ETH", "ANALOG", "MAIN"], "harness_definitions": [],
        "expected_netlist": [{"net": k, "members": sorted(set(v)), "scope": "project"} for k, v in sorted(nets.items())],
        "bindings": {"schlib_content_hash": sys.argv[2], "prior_sheet_state": "new", "prior_project_state": "new",
                     "prior_children": {"power": "new", "ethernet": "new", "analog": "new"}}}
json.dump(book, open(sys.argv[1], "w"), indent=1)
print({k: len(v) for k, v in objs.items()}, len(nets), "nets")
