#!/usr/bin/env python3
"""Writes examples/test-boards/mixsig-4l/MixSig4L.board.json: the 70 x 45 mm mixed-signal board as etch action inputs.

Board millimetres from the bottom-left origin, snapped to Altium's 1e-7 inch grid. Blocks: USB-C (top edge) and
the buck converter (top left), the MCU (centre left), the Ethernet controller with its crystal and terminations
(centre right), the RJ45 jack (right edge), the analog front end (bottom left) and the SWD header (left edge).
"""
import json
from pathlib import Path

OUT = Path(__file__).resolve().parents[1] / "examples/test-boards/mixsig-4l/MixSig4L.board.json"
W, H = 70, 45


def nm(value_mm: float) -> int:
    return round(round(value_mm * 1e6 / 2.54) * 2.54)


PLACE = {
    # USB-C on the top edge (mouth +Y, the drawing's PCB edge line on the board edge), CC and D+ pull-up resistors
    "X1": (31.0, H - 6.86, 0), "R1": (27.0, 34.0, 90), "R2": (35.0, 34.0, 90), "R3": (29.0, 31.0, 0),
    # buck converter, top left
    "U3": (14.0, 39.0, 0), "L1": (9.0, 39.0, 0), "C10": (17.5, 41.8, 0), "C11": (5.5, 36.0, 90),
    "R6": (10.0, 35.5, 0), "R7": (10.0, 33.8, 0),
    # MCU and its parts
    "U1": (22.0, 24.0, 0), "C3": (16.0, 30.2, 90), "C4": (25.8, 17.6, 0), "C5": (29.0, 28.5, 90),
    "C6": (19.5, 31.3, 0), "C7": (14.6, 22.2, 90), "C8": (12.9, 22.2, 90), "Y1": (12.5, 26.8, 180),
    "C1": (10.0, 29.5, 90), "C2": (10.0, 24.6, 90), "C9": (14.6, 19.0, 90), "R4": (24.0, 31.8, 90),
    "X2": (3.5, 22.0, 0), "LED1": (34.0, 6.0, 0), "R5": (31.0, 6.0, 0),
    # Ethernet controller, crystal, decoupling, terminations, centre taps, LED resistors
    "U2": (40.0, 20.0, 0), "Y2": (46.0, 27.5, 90), "C15": (43.4, 30.2, 0), "C16": (48.6, 30.2, 0),
    "C17": (40.0, 26.4, 0), "C18": (40.0, 13.6, 0), "C19": (46.0, 19.0, 90), "C20": (46.0, 22.6, 90),
    "C14": (34.6, 25.4, 90), "R12": (34.6, 14.6, 90),
    "R8": (46.0, 12.0, 90), "R9": (47.8, 12.0, 90), "R10": (49.6, 12.0, 90), "R11": (51.4, 12.0, 90),
    "C12": (46.9, 8.6, 0), "C13": (50.5, 8.6, 0), "FB2": (54.5, 8.6, 0),
    "R13": (63.0, 11.0, 0), "R14": (63.0, 33.0, 0),
    "X3": (W - 10.3, 22.0, 90),
    # analog front end, bottom left
    "X4": (6.0, 4.0, 90), "R15": (10.0, 7.5, 0), "R16": (12.5, 4.2, 90), "C23": (14.5, 4.2, 90),
    "U4": (17.5, 10.0, 0), "R17": (21.0, 13.5, 0), "C24": (23.5, 15.2, 90),
    "FB1": (22.0, 5.0, 0), "C21": (25.0, 7.0, 90), "C22": (27.0, 7.0, 90), "C25": (20.5, 7.4, 0),
}

RULES = [
    {"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "properties": {"gap_nm": 150000}},
    {"name": "PolygonClearance", "kind": "clearance", "scope1": "InPolygon", "scope2": "All", "properties": {"gap_nm": 250000}},
    {"name": "Width", "kind": "width", "scope1": "All", "properties": {"min_nm": 150000, "preferred_nm": 200000, "max_nm": 800000}},
    {"name": "WidthPower", "kind": "width", "scope1": "InNet('VBUS') Or InNet('SW') Or InNet('+3V3') Or InNet('+3V3A') Or InNet('GND')",
     "properties": {"min_nm": 250000, "preferred_nm": 400000, "max_nm": 800000}},
    {"name": "MaskSliverFinePitch", "kind": "minimum-solder-mask-sliver", "scope1": "InComponent('X1') Or InComponent('U1') Or InComponent('U2')",
     "scope2": "All", "properties": {"min_sliver_nm": 76200}},
    {"name": "SilkToSolderMaskClearance", "kind": "silk-to-solder-mask-clearance", "scope1": "IsPad", "scope2": "All",
     "properties": {"gap_nm": 150000, "clearance_to_exposed_copper": True}},
]

# Net classes and pairs for the routing constraints (pcb.routing.constraints.apply / design.pcb classes)
CLASSES = {"USB": ["USB_DP", "USB_DM"], "ETH_TX": ["TPOUT+", "TPOUT-"], "ETH_RX": ["TPIN+", "TPIN-"],
           "SPI": ["SPI_SCK", "SPI_MISO", "SPI_MOSI", "ETH_CS"], "ANALOG_NETS": ["AIN", "AFE_DIV", "AFE_OUT", "ADC_IN", "+3V3A"],
           "POWER_NETS": ["VBUS", "SW", "+3V3", "GND"]}
PAIRS = [{"name": "USB", "positive": "USB_DP", "negative": "USB_DM", "impedance_ohm": 90},
         {"name": "ETH_TX", "positive": "TPOUT+", "negative": "TPOUT-", "impedance_ohm": 100},
         {"name": "ETH_RX", "positive": "TPIN+", "negative": "TPIN-", "impedance_ohm": 100}]
CONSTRAINTS = [
    {"name": "USB_DIFF", "kind": "differential-pairs-routing", "scope1": "InNetClass('USB')", "properties": {
        "min_width_nm": 200000, "preferred_width_nm": 250000, "max_width_nm": 300000, "min_gap_nm": 150000, "preferred_gap_nm": 150000,
        "max_gap_nm": 250000, "max_uncoupled_nm": 6000000}},
    {"name": "ETH_DIFF", "kind": "differential-pairs-routing", "scope1": "InNetClass('ETH_TX') Or InNetClass('ETH_RX')", "properties": {
        "min_width_nm": 200000, "preferred_width_nm": 200000, "max_width_nm": 300000, "min_gap_nm": 150000, "preferred_gap_nm": 200000,
        "max_gap_nm": 300000, "max_uncoupled_nm": 8000000}},
    {"name": "ETH_TX_MATCH", "kind": "matched-lengths", "scope1": "InNetClass('ETH_TX')", "properties": {"tolerance_nm": 1270000}},
    {"name": "ETH_RX_MATCH", "kind": "matched-lengths", "scope1": "InNetClass('ETH_RX')", "properties": {"tolerance_nm": 1270000}},
    {"name": "USB_MATCH", "kind": "matched-lengths", "scope1": "InNetClass('USB')", "properties": {"tolerance_nm": 1270000}},
]
ROOMS = {"POWER": (2, 31, 22, 44), "MCU": (8, 15, 31, 33), "ETHERNET": (33, 6, 58, 33), "ANALOG": (2, 1, 29, 16)}


def board() -> dict:
    e = 0.3
    outline = [[nm(x), nm(y)] for x, y in ((e, e), (W - e, e), (W - e, H - e), (e, H - e))]
    return {
        "schema": "org.etch.example-board", "version": "1.0.0", "board_mm": [W, H], "layers": 4,
        "stackup": ["Top Layer (signal)", "Mid 1 (GND plane)", "Mid 2 (+3V3 plane)", "Bottom Layer (signal + GND pour)"],
        "placement": {d: {"at_nm": [nm(x), nm(y)], "rotation_udeg": rot * 1_000_000, "side": "top"} for d, (x, y, rot) in PLACE.items()},
        "rules": RULES, "batch_check": ["component-clearance"], "classes": CLASSES, "pairs": PAIRS, "constraints": CONSTRAINTS,
        "rooms": {k: [nm(v) for v in r] for k, r in ROOMS.items()},
        "pours": [{"name": name, "layer": layer, "net": net, "outline_nm": outline, "solid": True, "pour_over_same_net": True,
                   "remove_dead_copper": True}
                  for name, layer, net in (("GND_Top", "Top Layer", "GND"), ("GND_Bottom", "Bottom Layer", "GND"))],
        "stitching": [{"net_name": "GND", "step_nm": 4000000, "via_diameter_nm": 600000, "via_hole_nm": 300000,
                       "via_clearance_nm": 300000, "pullback_nm": 1000000, "stagger": False, "present": True}],
    }


if __name__ == "__main__":
    out = board()
    # The `routing` block is scripts/route_mixsig_board.py's output (a second stage over this file): keep it.
    if OUT.exists() and "routing" in (prior := json.loads(OUT.read_text())):
        out["routing"] = prior["routing"]
    OUT.write_text(json.dumps(out, indent=1))
    print(len(PLACE), "parts")
