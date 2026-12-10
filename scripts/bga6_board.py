"""Board data of the six-layer BGA test board (examples/test-boards/bga6), in board millimetres from the
bottom-left origin. Used by build_bga6_board.py.

Stackup (1.6 mm, six layers): L1 Top (signal, components) / L2 GND plane / L3 inner signal / L4 power plane
(+3V3 with a +1V0 split under the FPGA core) / L5 GND plane / L6 Bottom.
"""
from __future__ import annotations

import json

BOARD = (60.0, 45.0)
U1_AT, U2_AT = (36.0, 22.0), (16.0, 22.0)

# designator -> (x mm, y mm, rotation deg); top side
PLACE = {
    "U1": (*U1_AT, 0), "U2": (*U2_AT, 0), "Y1": (50.0, 34.0, 0),
    "X1": (34.5, 41.5, 90), "X2": (55.5, 17.0, 0), "LED1": (12.0, 41.0, 0), "R9": (16.0, 41.0, 0),
    # +1V0 decoupling above the FPGA core (inside the +1V0 split), +1V8 right of it
    "C1": (33.5, 33.0, 90), "C2": (35.0, 33.0, 90), "C3": (36.5, 33.0, 90), "C4": (38.0, 33.0, 90), "C5": (35.75, 36.5, 0),
    "C6": (42.0, 33.0, 90), "C7": (43.5, 33.0, 90),
    # +3V3 I/O decoupling right of the FPGA
    "C8": (46.5, 15.0, 0), "C9": (46.5, 17.5, 0), "C10": (46.5, 20.0, 0), "C11": (46.5, 24.0, 0), "C12": (46.5, 26.5, 0),
    "C13": (46.5, 29.0, 0), "C14": (50.0, 29.0, 0),
    "C15": (13.0, 28.0, 0), "C16": (19.0, 28.0, 0), "C17": (50.0, 37.5, 0),
    "R7": (13.0, 16.0, 90), "R8": (15.0, 16.0, 90),
    # configuration straps and pull-ups below the FPGA
    "R1": (31.0, 10.5, 90), "R2": (33.0, 10.5, 90), "R3": (35.0, 10.5, 90), "R4": (37.0, 10.5, 90), "R5": (39.0, 10.5, 90),
    "R6": (41.0, 10.5, 90),
}


def nm(v: float) -> int:
    return round(round(v * 1e6 / 2.54) * 2.54)


def board() -> dict:
    return {"board_mm": list(BOARD), "rules": RULES, "batch_check": ["component-clearance"],
            # The +1V0 split (SPLIT_1V0) does not survive Altium's save/reopen on an unrouted board (no +1V0 vias
            # yet): it is applied after the fanout.
            "planes": {k: v for k, v in PLANES.items() if k != "split_planes"}, "routing": {"managed_prefix": "bga6", "routes": []}, "silk": {"auto": {}}}


RULES = [
    {"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "properties": {"gap_nm": 100000}},
    {"name": "Width", "kind": "width", "scope1": "All", "properties": {"min_nm": 100000, "preferred_nm": 100000, "max_nm": 500000}},
    {"name": "WidthPower", "kind": "width", "scope1": "InNet('+3V3') Or InNet('+1V8') Or InNet('+1V0') Or InNet('GND')",
     "properties": {"min_nm": 200000, "preferred_nm": 250000, "max_nm": 1000000}},
    {"name": "HoleSize", "kind": "max-min-hole-size", "scope1": "All", "properties": {"min_nm": 200000, "max_nm": 1200000}},
    {"name": "AnnularRing", "kind": "minimum-annular-ring", "scope1": "IsVia", "properties": {"min_nm": 100000}},
    {"name": "HoleToHole", "kind": "hole-to-hole-clearance", "scope1": "All", "scope2": "All", "properties": {"gap_nm": 250000}},
    {"name": "HyperBusLengths", "kind": "matched-lengths", "scope1": " Or ".join(f"InNet('{n}')" for n in ["HR_CK", "HR_RWDS"] + [f"HR_DQ{i}" for i in range(8)]), "properties": {"tolerance_nm": 1270000}},
    {"name": "SilkToSolderMaskClearance", "kind": "silk-to-solder-mask-clearance", "scope1": "IsPad", "scope2": "All",
     "properties": {"gap_nm": 100000, "clearance_to_exposed_copper": True}},
]

# +1V0 split on the power plane: the FPGA core (VCCINT/VCCBRAM fanout vias) and a corridor up to the +1V0
# decouplers and header pin 3; the rest of the plane is +3V3.
_cx, _cy = U1_AT
PLANES = {"managed_prefix": "bga6",
          "internal_planes": [{"layer": "Internal Plane 1", "net_name": "GND"}, {"layer": "Internal Plane 2", "net_name": "+3V3"},
                              {"layer": "Internal Plane 3", "net_name": "GND"}],
          "split_planes": [{
    "id": "core-1v0", "layer": "Internal Plane 2", "net_name": "+1V0",
    "points_nm": [[nm(_cx - 3.6), nm(_cy - 4.4)], [nm(_cx + 2.4), nm(_cy - 4.4)], [nm(_cx + 2.4), nm(44.0)],
                   [nm(_cx - 3.6), nm(44.0)]]}]}


# Six-layer stack, 1.6 mm: (layer id, native name, role, copper nm, dielectric below nm). Altium V6 ids: Top 1,
# Mid-Layer 1 = 2, Internal Plane 1..3 = 39..41, Bottom 32.
STACK = [(1, "Top Layer", "signal", 35000, 200000), (39, "Internal Plane 1", "internal-plane", 35000, 300000),
         (2, "Mid-Layer 1", "signal", 35000, 400000), (40, "Internal Plane 2", "internal-plane", 35000, 300000),
         (41, "Internal Plane 3", "internal-plane", 35000, 200000), (32, "Bottom Layer", "signal", 35000, None)]


PLANE_NETS = {39: "GND", 40: "+3V3", 41: "GND"}


def edit_stack(cols: dict) -> None:
    nets = {r["spec"].get("net_name"): r["address"] for r in cols["nets"]}
    stack = cols["layer-stacks"][0]
    old = {l["layer_id"]: l for l in stack["spec"]["layers"]}
    template = old[1]
    layers = []
    for index, (lid, name, role, cu, height) in enumerate(STACK):
        row = json.loads(json.dumps(old.get(lid, template)))
        row.update({"index": index, "layer_id": lid, "name": name, "role": role, "copper_thickness_nm": cu,
                    "plane_net_address": nets[PLANE_NETS[lid]] if lid in PLANE_NETS else None})
        if height is not None:
            row["dielectric"]["height_nm"] = height
        layers.append(row)
    stack["spec"]["layers"] = layers
    stack["ownership"] = "managed"


def edit_place(cols: dict) -> None:
    for row in cols["components"]:
        x, y, rot = PLACE[row["spec"]["designator"]]
        row["spec"]["at_nm"], row["spec"]["rotation_udeg"], row["ownership"] = [nm(x), nm(y)], rot * 1_000_000, "managed"
