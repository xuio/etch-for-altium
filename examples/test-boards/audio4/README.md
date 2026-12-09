# Test board: four-channel line buffer (multi-channel + multi-board)

A complex test design built only through etch actions: one channel sheet repeated four times with `Repeat()`,
a second board (the demo USB-C 3.3 V supply, `examples/demo-usb-ldo`) joined in a multi-board project and a
wiring harness, a 2 x 2 panel and Draftsman drawings.

## Spec

| Block | Content |
|---|---|
| 3.3 V input | X1 (2-pin header: 3V3, GND), C1 10 uF bulk, power LED (R1 1k, LED1) |
| Mid-rail reference | R2/R3 10k divider, C2 10 uF: VREF = 1.65 V, into every channel through a sheet entry |
| Channel (x4, A to D) | X2 line input, C3 1 uF coupling, R4 100k bias to VREF, U1 op amp (gain 2: R6/R5 10k, R5 to VREF), C5 100 nF decoupling, R7 100R output resistor, C4 10 uF output coupling, X3 line output |

- Nets per channel: IN, INP, FB, AMP, OUTR, OUT (physical names INA ... OUTD); shared: +3V3, GND, VREF, LED_A.
- Channel naming: rooms `CH1`..`CH4` (FlatNumericWithNames), designators `$Component$ChannelAlpha` (R4A ... R4D).
- Parts (all in stock, economic assembly): TLV9061IDBVR (SOT-23-5), 0603 resistors (1 %), 0603 X5R/X7R
  capacitors (1 uF, 10 uF, 100 nF), 0603 green LED, 2.54 mm 1x2 pin headers.
- Board: 33 x 50 mm, 2 layers, FR-4 1.6 mm. Top: signals, +3V3 bus, GND pour. Bottom: GND pour, two spines
  (+3V3 x 18.8 mm, VREF x 19.6 mm) and one +3V3 jumper per channel. GND stitching vias at 5 mm.
- Rules: 0.2 mm clearance (0.3 mm to pours), 0.25 mm signals, 0.5 mm +3V3/GND, silk 0.15 mm to exposed copper,
  component clearance in the batch DRC.
- Layout: the channel is laid out once and offset at a 9 mm row pitch (`generate_board.py`); each channel room
  encloses its row.

## Files

| File | Written by | Used by |
|---|---|---|
| `EtchAudio.desired.json` | `generate_library.py` | SchLib (demo passives + op amp + signal headers; demo footprints) |
| book (generated at build time) | `generate_book.py` | `etch sheets apply` (Top + Channel) |
| `EtchAudio4.board.json` | `generate_board.py` | placement, rules, routes, pours, stitching, rooms, designators |
| `build.py` | | the audio board: libraries, sheets, channels, PCB, ECO, layout, DRC, renders |
| `build_system.py` | | multi-board project, harness, panel, Draftsman drawings (after `build.py` and the demo board) |

```sh
python3 examples/test-boards/audio4/build.py --instance <id> --work <host dir> \
  --pcblib-template <host PcbLib> --schdoc-template <blank host SchDoc>
python3 scripts/build_demo_board.py --instance <id> --work <host dir 2> ...      # the supply board
python3 examples/test-boards/audio4/build_system.py --instance <id> --work <host dir> --supply-work <host dir 2>
```

The SchDoc template must be a blank sheet (for example one made by `project.scaffold.apply` without a template).
