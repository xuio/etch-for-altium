#!/usr/bin/env python3
"""Build disposable region/body fixtures for native Altium API acceptance.

The generated PcbLib is test input, never a release library.  Altium Designer
is the authority: the fixture only passes when native open, inspect, render,
save, close, and reopen checks all succeed.
"""

from __future__ import annotations

import argparse
from pathlib import Path

from altium_monkey.altium_pcblib import AltiumPcbLib


STEP = b"""ISO-10303-21;
HEADER;
FILE_DESCRIPTION(('native acceptance wedge'),'2;1');
FILE_NAME('native-acceptance.step','2026-08-12T00:00:00',('etch'),(''),'', '', '');
FILE_SCHEMA(('CONFIG_CONTROL_DESIGN'));
ENDSEC;
DATA;
#1=APPLICATION_CONTEXT('configuration controlled 3d designs of mechanical parts and assemblies');
#2=PRODUCT_CONTEXT('',#1,'mechanical');
#3=PRODUCT('WEDGE','WEDGE','',(#2));
ENDSEC;
END-ISO-10303-21;
"""


def build(path: Path) -> None:
    library = AltiumPcbLib()

    region = library.add_footprint(
        "NATIVE-REGION-FIXTURE", description="Asymmetric copper region with one hole"
    )
    region.add_pad(designator="1", position_mils=(-100, 0), width_mils=40, height_mils=55)
    region.add_pad(designator="2", position_mils=(100, 0), width_mils=55, height_mils=40)
    region.add_region(
        outline_points_mils=[(-70, -45), (60, -45), (85, 10), (20, 65), (-70, 35)],
        hole_points_mils=[[(-15, -10), (15, -10), (15, 10), (-15, 10)]],
    )

    body = library.add_footprint(
        "NATIVE-BODY-FIXTURE", description="Asymmetric generic and embedded STEP bodies"
    )
    body.add_pad(designator="1", position_mils=(-80, 0), width_mils=45, height_mils=65)
    body.add_pad(designator="2", position_mils=(80, 0), width_mils=65, height_mils=45)
    body.add_component_body_rectangle(
        left_mils=-60, bottom_mils=-40, right_mils=70, top_mils=50,
        overall_height_mils=55, standoff_height_mils=5, model_type=0,
        name="GENERIC-ASYMMETRIC", body_color_3d=0x3366CC,
    )
    model = library.add_embedded_model(
        name="native-acceptance.step", model_data=STEP,
        model_id="4d65e890-bfc1-4b6b-9860-73d6e0e2c719",
        rotation_x_degrees=10, rotation_y_degrees=20,
        rotation_z_degrees=30, z_offset_mils=7,
    )
    body.add_component_body_rectangle(
        left_mils=-55, bottom_mils=-35, right_mils=65, top_mils=45,
        overall_height_mils=60, standoff_height_mils=7, model=model,
        model_type=1, name="STEP-ASYMMETRIC", body_color_3d=0x22AA55,
        model_3d_rotx_degrees=10, model_3d_roty_degrees=20,
        model_3d_rotz_degrees=30, model_3d_dz_mils=7,
    )

    path.parent.mkdir(parents=True, exist_ok=True)
    library.save(path)


def main() -> None:
    parser = argparse.ArgumentParser()
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    build(args.output)


if __name__ == "__main__":
    main()
