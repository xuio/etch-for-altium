#!/usr/bin/env python3
"""Demo enclosure for the public demo board (examples/demo-usb-ldo, 40 x 30 mm, 1.6 mm thick).

A two-part box written as STEP with the same minimal AP214 writer as the demo footprint models: a tray (floor and
four walls, 2 mm material, 1 mm side gap around the board) and a lid with one screw post that hangs down over U1.
The post is the deliberate intrusion that an enclosure clearance check must name. Model frame: millimetres, origin
at the board origin (lower-left board corner), z = 0 at the board top surface, so the model needs no offset other
than the placement chosen by `pcb.enclosure.plan`.
"""
from __future__ import annotations

import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "scripts"))
from generate_demo_footprints import Step  # noqa: E402

OUT = ROOT / "examples/demo-usb-ldo/models/demo-enclosure.step"
BOARD_W, BOARD_H, BOARD_T = 40.0, 30.0, 1.6
GAP, WALL = 1.0, 2.0
FLOOR_Z = -BOARD_T - 3.0          # floor top 3 mm under the board
LID_Z = 12.0                      # lid underside, above the 8.5 mm terminal blocks
POST = (17.0, 15.0, 3.0, 1.0)     # x, y, diameter, bottom z: over U1 (1.77 mm tall), the intended violation
SHELL, LID = (70, 75, 82), (90, 96, 104)


def build() -> str:
    step = Step("demo-enclosure")
    x0, y0 = -GAP - WALL, -GAP - WALL
    x1, y1 = BOARD_W + GAP + WALL, BOARD_H + GAP + WALL
    ix0, iy0, ix1, iy1 = -GAP, -GAP, BOARD_W + GAP, BOARD_H + GAP
    step.box(x0, y0, FLOOR_Z - WALL, x1, y1, FLOOR_Z, SHELL)                 # floor
    step.box(x0, y0, FLOOR_Z, ix0, y1, LID_Z, SHELL)                         # left wall
    step.box(ix1, y0, FLOOR_Z, x1, y1, LID_Z, SHELL)                         # right wall
    step.box(ix0, y0, FLOOR_Z, ix1, iy0, LID_Z, SHELL)                       # front wall
    step.box(ix0, iy1, FLOOR_Z, ix1, y1, LID_Z, SHELL)                       # back wall
    step.box(x0, y0, LID_Z, x1, y1, LID_Z + WALL, LID)                       # lid
    x, y, d, bottom = POST
    step.post_z(x, y, d, bottom, LID_Z, LID)                                 # lid screw post
    return step.text()


def main() -> int:
    OUT.parent.mkdir(parents=True, exist_ok=True)
    OUT.write_text(build(), encoding="ascii")
    print(OUT.relative_to(ROOT))
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
