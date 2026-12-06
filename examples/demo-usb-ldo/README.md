# Demo library: USB-C 3.3 V supply and I2C sensor parts

`EtchDemo.desired.json` is a small public SchLib bundle for a demo design: a USB-C powered 3.3 V LDO with a
power LED and an output header, plus an I2C temperature sensor sheet. It holds RES, CAP, LED, TP,
LDO_3V3_SOT23-5 (AP2112K-3.3 pinout), USB_C_POWER, HDR_1X2, HDR_1X6 and TEMP_SENSOR_I2C (LM75 pinout).

The symbols follow Altium's own conventions: 100 mil grid, pin hot ends on the grid, boxed bodies with the
default light-yellow fill (`#FFFFB0`) and dark-red outline (`#800000`, smallest width), passive glyphs in blue
(`#0000FF`, small width), black pins, 200 mil pins on boxed parts, supply on top and ground at the bottom, and
no pin numbers on two-pin passives.

Build and check it in Altium:

```sh
python3 scripts/generate_demo_library.py            # rewrites EtchDemo.desired.json
etch new EtchDemo.SchLib
etch apply EtchDemo.SchLib examples/demo-usb-ldo/EtchDemo.desired.json
etch render EtchDemo.SchLib --only RES --only LDO_3V3_SOT23-5   # any symbol names
```

Each symbol links its footprint in `EtchDemoFootprints` (see below).

## Footprint library

`EtchDemoFootprints.desired.json` is the matching PcbLib bundle, written by `python3 scripts/generate_demo_footprints.py`.
Lands follow IPC-7351B at density level N (the script holds the package min/max dimensions and the land equations):

| Footprint | Used by | Package |
|---|---|---|
| RESC1608X55N, CAPC1608X90N, LEDC1608X80N | RES, CAP, LED | 0603 chip (LED pads `K`/`A`, cathode bar on the silk) |
| SOT95P280X145-5N | LDO_3V3_SOT23-5 | SOT-23-5 |
| SOIC127P600X175-8N | TEMP_SENSOR_I2C | SO-8, 3.9 mm body |
| HDR254P1X02V, HDR254P1X06V | HDR_1X2, HDR_1X6 | 2.54 mm pin headers, vertical |
| TP150R | TP | 1.5 mm SMD test pad |
| USB_C_RECEPT_TOP_16P | USB_C_POWER | 16-pin USB 2.0 Type-C receptacle, top mount (HRO TYPE-C-31-M-12 land pattern), used power-only: D+/D- and SBU pads stay unconnected |

The 3D bodies are multi-solid models the script builds from the datasheet dimensions (body, leads or
terminations, contacts and markings as separate coloured solids, with the package standoff) and writes as STEP
files (`EtchDemoFootprints.desired.assets/`); no downloaded models. The USB-C receptacle has an obround shell
(swept as planar segments), the tongue with 12 contacts per side, two locating pegs, four shell tabs and the lead tails. Each footprint carries one `.Designator`
string (40 mil, 6 mil stroke) above its courtyard; silk never touches a land. Check the USB-C land pattern against the maker's drawing before you order boards.

```sh
python3 scripts/generate_demo_footprints.py
etch new EtchDemoFootprints.PcbLib
etch apply EtchDemoFootprints.PcbLib examples/demo-usb-ldo/EtchDemoFootprints.desired.json
```

## Schematic book

`EtchDemo.book.json` is a two-sheet book (Power.SchDoc with the USB-C input, LDO, LED and headers; Sensor.SchDoc with
the I2C temperature sensor) that uses the symbols above. Regenerate it with
`python3 scripts/generate_demo_book.py examples/demo-usb-ldo/EtchDemo.book.json <schlib content hash>` and draw it with
`etch sheets apply EtchDemo.book.json --project <new empty project dir>\EtchDemoUsbLdo.PrjPcb --target Power.SchDoc
--library <EtchDemo.SchLib> --library-hashes <hashes.json> --template <a scaffolded Power.SchDoc> --json`.
Status: the netlist matches and both sheets pass `etch lint` (A4, filled title blocks, left-to-right flow, supply
ports up, ground ports down, decouplers at their pins). Wire ends at pins are computed from this library, so the
book follows the symbol geometry. Every symbol links its footprint, so the book has no provisional entries; SCL
carries a No ERC marker because the off-board I2C host on J3 drives it. Both libraries converge in one apply pass.
## Board

`EtchDemoUsbLdo.board.json` (written by `python3 scripts/generate_demo_board.py`) is the 40 x 30 mm two-layer board as
etch action inputs, in board millimetres from the bottom-left origin and snapped to Altium's 1e-7 inch grid:

| Step | etch action | Input in the file |
|---|---|---|
| Placement | `design.pcb.apply` (component transforms in a desired bundle from `design.pcb.pull`) | `placement` |
| Rules | `pcb.rules.apply` | `rules` (0.2 mm clearance, 0.3 mm to pours, 0.25 mm signals, 0.5 mm VBUS/+3V3/GND) |
| Routes and vias | `pcb.routing.topology.apply` | `routing` (one +3V3 jumper on the bottom layer) |
| GND pours, top and bottom | `design.pcb.apply` (polygon resources) | `pours` |
| GND via stitching | `pcb.stitching.apply` | `stitching` |
| Designators | `pcb.silkscreen.apply` (Altium's autoposition and silkscreen clipping) | `designators` |

A board under a candidate work root (the daily work root or `<work root>\canaries\`) applies without an approval.
Status: placed, routed, poured and stitched. There are no clearance, short-circuit, width or unrouted-net
violations. Altium's DRC still reports silkscreen text clearances and solder mask slivers: each footprint carries its
own `.Designator` text next to the component designator, and the USB-C receptacle's 0.5 mm pitch pads are below
Altium's default 10 mil mask sliver.
