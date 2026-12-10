#!/usr/bin/env python3
"""Writes EtchAudio4.board.json: the 33 x 50 mm two-layer four-channel line buffer as etch action inputs.

Board millimetres from the bottom-left origin, snapped to Altium's 1e-7 inch grid. The four channels are one
layout repeated at a 9 mm row pitch (the channel block is written once and offset per channel: etch has no
"copy room format" action). Pad positions come from the demo footprint library, so a route names its ends by pad
("R4A.2") and only its bends by coordinate.

Layers: top = signals, +3V3 bus in the supply block, GND pour; bottom = GND pour, two vertical spines (+3V3 at
x 18.8, VREF at x 19.6) and one short +3V3 jumper per channel from the op amp supply pin.
"""
import json
import math
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
OUT = HERE / "EtchAudio4.board.json"
W, H = 33, 50
ROWS = [5.0, 14.0, 23.0, 32.0]
ALPHA = "ABCD"


def nm(value_mm: float) -> int:
    return round(round(value_mm * 1e6 / 2.54) * 2.54)


def _mm(v: str) -> float: return float(str(v).replace("mm", ""))


_FP = {r["name"]: {p["designator"]: (_mm(p["x"]), _mm(p["y"])) for p in r["spec"]["primitives"] if p.get("kind") == "pad"}
       for r in json.loads((ROOT / "examples/demo-usb-ldo/EtchDemoFootprints.desired.json").read_text())["resources"]}
FOOTPRINT = {"R": "RESC1608X55N", "C": "CAPC1608X90N", "LED": "LEDC1608X80N", "U": "SOT95P280X145-5N", "X": "HDR254P1X02V"}
PIN_TO_PAD = {"LED": {"1": "A", "2": "K"}}

# ---- placement: designator -> (x, y, rotation)
SUPPLY = {"X1": (3.0, 44.0, 0), "C1": (6.0, 46.0, 90), "R1": (9.0, 46.0, 90), "LED1": (9.0, 42.5, 90),
          "R2": (13.0, 46.0, 90), "R3": (13.0, 42.5, 90), "C2": (16.0, 43.5, 90)}
CHANNEL = {"X2": (3.0, 0.0, 0), "C3": (7.0, 1.27, 0), "R4": (10.0, -1.2, 90), "U1": (14.0, 0.0, 0),
           "R5": (16.3, -3.0, 90), "R6": (14.0, 3.2, 180), "C5": (17.6, 1.0, 90), "R7": (22.0, 1.27, 0),
           "C4": (25.5, 1.27, 0), "X3": (30.0, 0.0, 0)}


def des(base: str, ch: int) -> str: return f"{base}{ALPHA[ch]}"


PLACE = dict(SUPPLY)
for _ch, _y0 in enumerate(ROWS):
    for _base, (_x, _y, _r) in CHANNEL.items():
        PLACE[des(_base, _ch)] = (_x, _y0 + _y, _r)


def _prefix(designator: str) -> str:
    return "LED" if designator.startswith("LED") else designator[0]


def pad(ref: str) -> tuple[float, float]:
    designator, pin = ref.rsplit(".", 1)
    x, y, rot = PLACE[designator]
    prefix = _prefix(designator)
    px, py = _FP[FOOTPRINT[prefix]][PIN_TO_PAD.get(prefix, {}).get(pin, pin)]
    c, s = round(math.cos(math.radians(rot)), 9), round(math.sin(math.radians(rot)), 9)
    return (round(x + px * c - py * s, 4), round(y + px * s + py * c, 4))


P, S = 0.5, 0.25
T, B = "Top Layer", "Bottom Layer"
PATHS: list[tuple[str, str, float, list]] = []   # (net, layer, width, points: pad refs or (x, y))
VIAS: list[tuple[str, tuple[float, float]]] = []


def path(net, layer, width, *points): PATHS.append((net, layer, width, list(points)))
def via(net, x, y): VIAS.append((net, (x, y)))


# ---- supply block: +3V3 bus on top (y 48), LED, VREF divider, vias into the bottom spines
path("+3V3", T, P, "X1.1", (3.0, 48.0), (6.0, 48.0), (9.0, 48.0), (13.0, 48.0), (18.8, 48.0))
for ref, x in (("C1.2", 6.0), ("R1.2", 9.0), ("R2.2", 13.0)):
    path("+3V3", T, P, ref, (x, 48.0))
via("+3V3", 18.8, 48.0)
path("GND", T, P, "C1.1", (6.0, 43.9)); via("GND", 6.0, 43.9)
path("LED_A", T, S, "R1.1", "LED1.1")
path("GND", T, P, "LED1.2", (9.0, 40.6)); via("GND", 9.0, 40.6)
path("VREF", T, S, "R2.1", (13.0, 44.25), "R3.2")
path("VREF", T, S, (13.0, 44.25), (16.0, 44.25), (19.6, 44.25)); via("VREF", 19.6, 44.25)
path("VREF", T, S, "C2.2", (16.0, 44.25))
path("GND", T, P, "R3.1", (13.0, 40.6)); via("GND", 13.0, 40.6)
path("GND", T, P, "C2.1", (16.0, 41.4)); via("GND", 16.0, 41.4)

# ---- bottom spines, split at every channel tee
_plus = [48.0] + [y0 + 3.1 for y0 in reversed(ROWS)]
_vref = [44.25] + [y0 - 3.8 for y0 in reversed(ROWS)]
path("+3V3", B, P, *[(18.8, y) for y in _plus])
path("VREF", B, S, *[(19.6, y) for y in _vref])

# ---- one channel, repeated
for ch, y0 in enumerate(ROWS):
    d = lambda base, pin: f"{des(base, ch)}.{pin}"  # noqa: E731
    n = lambda base: f"{base}{ALPHA[ch]}"  # noqa: E731
    y = lambda dy: y0 + dy  # noqa: E731
    path(n("IN"), T, S, d("X2", 1), d("C3", 1))
    path(n("INP"), T, S, d("C3", 2), (8.8, y(1.27)), (8.8, y(-0.4)), d("R4", 2), (10.7, y(-0.4)), (11.25, y(-0.95)), d("U1", 3))
    path("GND", T, P, d("U1", 2), (11.3, y(0.0))); via("GND", 11.3, y(0.0))
    path(n("AMP"), T, S, d("U1", 1), (12.84, y(3.2)), d("R6", 2))
    path(n("AMP"), T, S, d("R6", 2), (13.2, y(4.2)), (20.2, y(4.2)), (21.2, y(3.2)), d("R7", 1))
    path(n("FB"), T, S, d("U1", 4), (16.3, y(-0.95)), (16.3, y(3.2)), d("R6", 1))
    path(n("FB"), T, S, (16.3, y(-0.95)), d("R5", 2))
    path("VREF", T, S, d("R4", 1), (10.0, y(-3.8)), (16.3, y(-3.8)), (19.6, y(-3.8)))
    path("VREF", T, S, d("R5", 1), (16.3, y(-3.8)))
    via("VREF", 19.6, y(-3.8))
    path("+3V3", T, P, d("U1", 5), (15.4, y(2.0))); via("+3V3", 15.4, y(2.0))
    path("+3V3", B, P, (15.4, y(2.0)), (16.5, y(3.1)), (17.6, y(3.1)), (18.8, y(3.1)))
    path("+3V3", T, P, d("C5", 2), (17.6, y(3.1))); via("+3V3", 17.6, y(3.1))
    path("GND", T, P, d("C5", 1), (17.6, y(-1.0))); via("GND", 17.6, y(-1.0))
    path(n("OUTR"), T, S, d("R7", 2), d("C4", 1))
    path(n("OUT"), T, S, d("C4", 2), d("X3", 1))

RULES = [
    {"name": "Clearance", "kind": "clearance", "scope1": "All", "scope2": "All", "properties": {"gap_nm": 200000}},
    {"name": "PolygonClearance", "kind": "clearance", "scope1": "InPolygon", "scope2": "All", "properties": {"gap_nm": 300000}},
    {"name": "Width", "kind": "width", "scope1": "All", "properties": {"min_nm": 200000, "preferred_nm": 250000, "max_nm": 600000}},
    {"name": "WidthPower", "kind": "width", "scope1": "InNet('+3V3') Or InNet('GND')",
     "properties": {"min_nm": 250000, "preferred_nm": 500000, "max_nm": 600000}},
    {"name": "SilkToSolderMaskClearance", "kind": "silk-to-solder-mask-clearance", "scope1": "IsPad", "scope2": "All",
     "properties": {"gap_nm": 150000, "clearance_to_exposed_copper": True}},
]
POUR_INSET_MM = 0.3
STITCHING = [{"net_name": "GND", "step_nm": 5000000, "via_diameter_nm": 600000, "via_hole_nm": 300000,
              "via_clearance_nm": 300000, "pullback_nm": 1000000, "stagger": False, "present": True}]
TEXT_HEIGHT_MM, TEXT_STROKE_MM = 0.8, 0.15
# designator text centre offset from the part origin (dx, dy, rotation)
LABEL = {"X1": (0.0, 3.4, 0), "C1": (0.0, 3.0, 0), "R1": (-1.5, 0.0, 90), "LED1": (-1.5, 0.0, 90),
         "R2": (-1.5, 0.0, 90), "R3": (-1.5, 0.0, 90), "C2": (1.5, 0.0, 90)}
CH_LABEL = {"X2": (0.0, 3.5, 0), "C3": (0.0, 1.6, 0), "R4": (-1.4, 0.0, 90), "U1": (0.0, -2.7, 0),
            "R5": (1.4, 0.0, 90), "R6": (-3.0, 0.0, 0), "C5": (1.4, 0.0, 90), "R7": (0.0, -1.6, 0),
            "C4": (0.0, -1.6, 0), "X3": (0.0, 3.5, 0)}


def designators() -> dict:
    out = {}
    for designator, (x, y, _r) in PLACE.items():
        base = designator if designator in LABEL else designator[:-1]
        dx, dy, rot = (LABEL if designator in LABEL else CH_LABEL)[base]
        out[designator] = (x + dx, y + dy, rot)
    return out


def _ownership(route_id: str) -> int:
    """The host keys a managed route by a 16-bit hash of prefix + id (SHA-256, first two bytes little-endian), so
    ids are chosen to keep those keys distinct (about one collision per board at this route count otherwise)."""
    import hashlib
    item = int.from_bytes(hashlib.sha256(f"pcb-topology-item:{PREFIX}\n{route_id}".encode()).digest()[:2], "little")
    return item or 1


def _unique_ids(rows: list[dict]) -> list[dict]:
    seen: set[int] = set()
    for row in rows:
        base, n = row["id"], 0
        while _ownership(row["id"]) in seen:
            n += 1
            row["id"] = f"{base}-r{n}"
        seen.add(_ownership(row["id"]))
    return rows


PREFIX = "audio4"


def routes() -> list[dict]:
    rows = []
    for pi, (net, layer, width, pts) in enumerate(PATHS):
        xy = [pad(p) if isinstance(p, str) else p for p in pts]
        for si, (a, b) in enumerate(zip(xy, xy[1:])):
            if [nm(a[0]), nm(a[1])] == [nm(b[0]), nm(b[1])]:
                continue  # a pad that already sits on the bend (a zero-length track does not survive a save)
            rows.append({"id": f"{net}-{pi}-{si}", "family": "track", "properties": {
                "layer": layer, "net_name": net, "start_nm": [nm(a[0]), nm(a[1])], "end_nm": [nm(b[0]), nm(b[1])],
                "width_nm": nm(width), "locked": False}})
    for vi, (net, (x, y)) in enumerate(VIAS):
        rows.append({"id": f"{net}-via-{vi}", "family": "via", "properties": {
            "net_name": net, "at_nm": [nm(x), nm(y)], "diameter_nm": nm(0.6), "hole_diameter_nm": nm(0.3),
            "start_layer": T, "stop_layer": B, "locked": False}})
    return _unique_ids(rows)


def board() -> dict:
    e = POUR_INSET_MM
    outline = [[nm(x), nm(y)] for x, y in ((e, e), (W - e, e), (W - e, H - e), (e, H - e))]
    return {
        "schema": "org.etch.example-board", "version": "1.0.0", "board_mm": [W, H], "layers": 2,
        "placement": {d: {"at_nm": [nm(x), nm(y)], "rotation_udeg": r * 1_000_000, "side": "top"} for d, (x, y, r) in PLACE.items()},
        "rules": RULES, "batch_check": ["component-clearance"],
        "routing": {"managed_prefix": PREFIX, "routes": routes()},
        "pours": [{"name": name, "layer": layer, "net": "GND", "outline_nm": outline, "solid": True, "pour_over_same_net": True,
                   "remove_dead_copper": True} for name, layer in (("GND_Top", T), ("GND_Bottom", B))],
        "stitching": STITCHING,
        "rooms": {f"CH{ch + 1}": [nm(0.5), nm(y0 - 4.55), nm(W - 0.5), nm(y0 + 4.45)] for ch, y0 in enumerate(ROWS)},
        "designators": [{"designator": d, "centre_nm": [nm(x), nm(y)], "rotation_udeg": r * 1_000_000,
                         "text_height_nm": nm(TEXT_HEIGHT_MM), "stroke_width_nm": nm(TEXT_STROKE_MM)}
                        for d, (x, y, r) in designators().items()],
    }


if __name__ == "__main__":
    text = json.dumps(board(), indent=1) + "\n"
    if "--check" in sys.argv:
        sys.exit(0 if OUT.read_text() == text else 1)
    OUT.write_text(text)
    print(OUT.name, len(board()["routing"]["routes"]), "routes")
