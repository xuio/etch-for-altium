#!/usr/bin/env python3
"""Writes examples/demo-usb-ldo/EtchDemoUsbLdo.board.json: the 40 x 30 mm two-layer board as etch action inputs.

The file holds what the board is made of, in board millimetres from the bottom-left origin: component placement
(design.pcb.apply component transforms), design rules (pcb.rules.apply), routes and vias (pcb.routing.topology.apply),
the two GND pours (design.pcb.apply polygons), GND via stitching (pcb.stitching.apply) and explicit designator
positions (pcb.silkscreen.apply placements). Coordinates are snapped to Altium's 1e-7 inch grid, the value Altium reads back.
"""
import json
import sys
from pathlib import Path

OUT = Path(__file__).resolve().parents[1] / "examples/demo-usb-ldo/EtchDemoUsbLdo.board.json"


def nm(value_mm: float) -> int:
    """Board millimetres to the nanometre value Altium stores (1e-7 inch units) and reads back."""
    return round(round(value_mm * 1e6 / 2.54) * 2.54)


# designator: (x mm, y mm, rotation deg); top side
PLACE = {"X1": (6.86, 15, 90), "R1": (11.0, 13.75, 180), "R2": (11.0, 16.75, 180), "C1": (13.1, 15.0, 90),
         "U1": (17.0, 15.0, 0), "C2": (20.5, 15.175, 90), "R3": (24.0, 24.0, 180), "LED1": (27.0, 24.0, 180),
         "U2": (28.0, 15.0, 180), "C3": (25.525, 11.2, 90), "R4": (34.0, 12.27, 270), "R5": (34.5, 15.19, 90),
         "R6": (35.0, 19.0, 90), "X2": (37.5, 6.0, 0), "X3": (37.5, 16.905, 180)}

RULES = [
    {"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "properties": {"gap_nm": 200000}},
    {"name": "PolygonClearance", "kind": "clearance", "scope1": "InPolygon", "scope2": "All", "properties": {"gap_nm": 300000}},
    {"name": "Width", "kind": "width", "scope1": "All", "properties": {"min_nm": 200000, "preferred_nm": 250000, "max_nm": 600000}},
    {"name": "WidthPower", "kind": "width", "scope1": "InNet('VBUS') Or InNet('+3V3') Or InNet('GND')",
     "properties": {"min_nm": 250000, "preferred_nm": 500000, "max_nm": 600000}},
    # The USB-C receptacle's 0.5 mm pitch lands leave 0.2-0.25 mm solder mask webs, below Altium's default 10 mil
    # sliver. A 0.1 mm (4 mil) web is the usual board-house minimum for green LPI mask, so the receptacle gets its
    # own scoped rule; the board-wide 10 mil default stays for every other part.
    {"name": "MaskSliverUsbC", "kind": "minimum-solder-mask-sliver", "scope1": "InComponent('X1')",
     "scope2": "InComponent('X1')", "properties": {"min_sliver_nm": 101600}},
    # Altium's default silk rule keeps silk 10 mil from the solder mask opening. Board houses state silk-to-pad, so
    # the rule measures to exposed copper at their usual 0.15 mm; the footprints keep silk at least that far from
    # every land (the hand-drawn 0603 lands put two short silk ticks between the pads).
    {"name": "SilkToSolderMaskClearance", "kind": "silk-to-solder-mask-clearance", "scope1": "IsPad", "scope2": "All",
     "properties": {"gap_nm": 150000, "clearance_to_exposed_copper": True}},
]

# net: [(layer T/B, width mm, polyline points mm), ...]
P, S = 0.5, 0.25  # power, signal width (mm)
# net: [(layer, width, [points...]), ...]; polyline points in mm
PATHS = {
  "VBUS": [("T", P, [(6.86, 12.6), (14.6, 12.6), (14.6, 15.775), (13.1, 15.775)]),
           ("T", P, [(14.6, 15.775), (14.775, 15.95), (15.838, 15.95)]),
           ("T", P, [(14.6, 14.05), (15.838, 14.05)]),
           ("T", P, [(6.86, 17.4), (9.2, 17.4), (9.2, 17.95), (13.1, 17.95), (13.1, 15.775)])],
  "CC1": [("T", S, [(6.86, 13.75), (10.175, 13.75)])],
  "CC2": [("T", S, [(6.86, 16.75), (10.175, 16.75)])],
  "GND": [("T", P, [(11.825, 13.75), (11.825, 16.75)]),
          ("T", P, [(13.1, 14.225), (11.825, 14.225)]),
          ("T", P, [(15.838, 15.0), (17.0, 15.0)]),
          ("T", P, [(20.5, 14.4), (20.5, 13.3)]),
          ("T", P, [(25.525, 14.365), (24.3, 14.365), (24.3, 16.905), (25.525, 16.905)]),
          ("T", P, [(24.3, 15.635), (25.525, 15.635)]),
          ("T", P, [(24.3, 15.635), (23.4, 15.635)]),
          ("T", P, [(25.525, 10.425), (25.525, 9.1)]),
          ("T", P, [(30.475, 16.905), (30.475, 18.0)]),
          ("T", P, [(27.775, 24.0), (28.9, 24.0)]),
          ("T", P, [(6.86, 11.8), (6.29, 10.675)]),
          ("T", P, [(6.86, 18.2), (6.29, 19.325)])],
  "+3V3": [("T", P, [(18.163, 15.95), (22.0, 15.95)]),
           ("T", P, [(22.0, 13.095), (22.0, 26.0), (35.0, 26.0), (35.0, 19.825)]),
           ("T", P, [(22.0, 24.0), (23.175, 24.0)]),
           ("T", P, [(22.0, 13.095), (25.525, 13.095), (25.525, 11.975), (26.4, 11.975), (26.93, 11.445), (34.0, 11.445),
                     (35.2, 11.445), (36.09, 10.555), (37.5, 10.555), (37.5, 7.27)]),
           ("B", P, [(34.5, 17.1), (35.2, 16.4), (35.2, 11.445)]),
           ("T", P, [(34.5, 16.015), (34.5, 17.1)])],
  "LED_A": [("T", S, [(24.825, 24.0), (26.225, 24.0)])],
  "SDA": [("T", S, [(30.475, 13.095), (37.5, 13.095)])],
  "SCL": [("T", S, [(30.475, 14.365), (36.229, 14.365), (37.5, 15.635)])],
  "ALERT": [("T", S, [(30.475, 15.635), (32.0, 15.635), (32.0, 17.6), (32.575, 18.175), (37.5, 18.175)])],
}
VIAS = {"GND": [(11.825, 15.25), (20.5, 13.3), (23.4, 15.635), (25.525, 9.1), (30.475, 18.0), (28.9, 24.0)],
        "+3V3": [(34.5, 17.1), (35.2, 11.445)]}
LAYER = {"T": "Top Layer", "B": "Bottom Layer"}
POUR_INSET_MM = 0.3
STITCHING = [{"net_name": "GND", "step_nm": 5000000, "via_diameter_nm": 600000, "via_hole_nm": 300000,
              "via_clearance_nm": 300000, "pullback_nm": 1000000, "stagger": False, "present": True}]
# designator: (text centre x mm, y mm, rotation deg): outside the part, readable from the bottom or the right edge,
# clear of lands and vias, inside the board edge. 1.0 mm text with a 0.15 mm stroke, a common board-house minimum.
DESIGNATOR_AT = {"X1": (4.5, 21.3, 0), "R1": (11.0, 12.4, 0), "R2": (11.0, 18.1, 0), "C1": (13.6, 17.4, 0),
                 "U1": (17.0, 12.3, 0), "C2": (20.5, 17.4, 0), "R3": (24.0, 25.5, 0), "LED1": (27.0, 25.5, 0),
                 "U2": (28.0, 18.7, 0), "C3": (23.7, 11.2, 0), "R4": (34.0, 9.9, 0), "R5": (33.1, 15.19, 90),
                 "R6": (33.55, 19.0, 90), "X2": (34.6, 6.0, 0), "X3": (37.5, 25.6, 0)}
TEXT_HEIGHT_MM, TEXT_STROKE_MM = 1.0, 0.15


def routes() -> list[dict]:
    rows = []
    for net, paths in PATHS.items():
        for pi, (layer, width, pts) in enumerate(paths):
            for si, (a, b) in enumerate(zip(pts, pts[1:])):
                rows.append({"id": f"{net}-{pi}-{si}", "family": "track", "properties": {
                    "layer": LAYER[layer], "net_name": net, "start_nm": [nm(a[0]), nm(a[1])], "end_nm": [nm(b[0]), nm(b[1])],
                    "width_nm": nm(width), "locked": False}})
    for net, vias in VIAS.items():
        for vi, (x, y) in enumerate(vias):
            rows.append({"id": f"{net}-via-{vi}", "family": "via", "properties": {
                "net_name": net, "at_nm": [nm(x), nm(y)], "diameter_nm": nm(0.6), "hole_diameter_nm": nm(0.3),
                "start_layer": "Top Layer", "stop_layer": "Bottom Layer", "locked": False}})
    return rows


def board() -> dict:
    e = POUR_INSET_MM
    outline = [[nm(x), nm(y)] for x, y in ((e, e), (40 - e, e), (40 - e, 30 - e), (e, 30 - e))]
    return {
        "schema": "org.etch.example-board", "version": "1.0.0", "board_mm": [40, 30], "layers": 2,
        "placement": {d: {"at_nm": [nm(x), nm(y)], "rotation_udeg": rot * 1_000_000, "side": "top"} for d, (x, y, rot) in PLACE.items()},
        "rules": RULES,
        # Altium's batch DRC set of a new board leaves Component Clearance out; without it a 3D collision is never drawn
        # as a DRC violation (green) in Altium's own view or in `render.document drc`.
        "batch_check": ["component-clearance"],
        "routing": {"managed_prefix": "demo", "routes": routes()},
        "pours": [{"name": name, "layer": layer, "net": "GND", "outline_nm": outline, "solid": True, "pour_over_same_net": True,
                   "remove_dead_copper": True} for name, layer in (("GND_Top", "Top Layer"), ("GND_Bottom", "Bottom Layer"))],
        "stitching": STITCHING,
        "designators": [{"designator": d, "centre_nm": [nm(x), nm(y)], "rotation_udeg": rot * 1_000_000,
                         "text_height_nm": nm(TEXT_HEIGHT_MM), "stroke_width_nm": nm(TEXT_STROKE_MM)} for d, (x, y, rot) in DESIGNATOR_AT.items()],
    }


if __name__ == "__main__":
    text = json.dumps(board(), indent=1) + "\n"
    if "--check" in sys.argv:
        sys.exit(0 if OUT.read_text() == text else 1)
    OUT.write_text(text)
    print(OUT.name, len(board()["routing"]["routes"]), "routes")
